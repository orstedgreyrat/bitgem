// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

// MinerLinux/ValidatorPage.axaml.cs is the same page for Avalonia: change both.

using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using Bitgem.Wallet;
using Microsoft.Win32;

namespace Bitgem.Miner;

/// <summary>Being a validator: the bond, the name, signing, and how the reward is divided.</summary>
public partial class ValidatorPage : UserControl
{
    private static ValidatorService V => App.Validator;
    private static MainWindow Host => (MainWindow)Application.Current.MainWindow;
    private bool _filling, _busy;
    /// <summary>The name on the chain that the field shows; the person's own text is never replaced.</summary>
    private string _shown = "";
    private string? _nameNote;
    /// <summary>The name in the chain is being changed, and the name that was applied before the GEM are locked.</summary>
    private bool _naming;
    private string _applied = "";
    private bool _bonded;
    private ValidatorAction _action;
    private IReadOnlyList<ValidatorRow> _rows = [];
    public ValidatorPage()
    {
        _filling = true;
        InitializeComponent();
        foreach (var d in ValidatorService.LockTimes) Days.Items.Add(new ComboBoxItem { Content = $"{ValidatorLook.LockName(d)} · {ValidatorLook.LockWeight(d)}", Tag = d });
        foreach (var c in Enumerable.Range(0, 11)) Fee.Items.Add(new ComboBoxItem { Content = $"{c}%", Tag = c });
        (Days.SelectedIndex, Fee.SelectedIndex) = (0, 5);
        foreach (var c in Enumerable.Range(0, PoolOffer.MaxFee + 1)) PoolFee.Items.Add(new ComboBoxItem { Content = $"{c}%", Tag = c });
        _filling = false;
        ShowName();
    }

    private int ChosenDays => Days.SelectedItem is ComboBoxItem { Tag: int d } ? d : ValidatorService.LockTimes[0];
    /// <summary>The GEM to lock; while the field is not right, the last amount that was.</summary>
    private int ChosenGem => ValidatorService.ParseGem(AmountField.Text) is { } g && ValidatorService.GemProblem(g) is null ? _gem = g : _gem;
    private int _gem = ValidatorService.MinGem;
    private int ChosenFee => Fee.SelectedItem is ComboBoxItem { Tag: int c } ? c : 5;

    /// <summary>The half of the window's card that is about the validator.</summary>
    internal Grid TakeHalf() { Parts.Children.Remove(Half); return Half; }

    /// <summary>An address as the fields show it; the tip and the Copy button have all of it.</summary>
    internal static string Short(string a) => a.Length > 30 ? $"{a[..14]}…{a[^8..]}" : a;
    private string _address = "";

    /// <summary>The balance beside the title, and what is not ready yet for the line below the field: there is room for it.</summary>
    private static (string Balance, string Coming) Split(GemBalance? has) =>
        (has?.Text ?? "").Split(" · ", 2) is [var now, var later] ? (now, later.Replace(" not", " GEM not") + ". ") : (has?.Text ?? "", "");

    /// <summary>Called when the page opens.</summary>
    public void Open()
    {
        Refresh();
    }

    public void Refresh()
    {
        var connected = App.Mining.Data.Redeem;
        var has = V.Known ? App.Wallet.BalanceOf(V.Owner ?? connected, V.Height) : null;
        (Balance.Text, var coming) = Split(has);
        var k = ValidatorLook.Of(V, ChosenFee, ChosenDays, connected.Length > 0, ChosenGem, has);
        (StateText.Text, Big.Text, Unit.Text, Line.Text) = (k.State, k.Big, k.Unit, k.Line);
        _action = k.Action;
        Act.Content = k.Button;
        // The other half of the card has the button that starts mining.
        Show(Act, k.Action != ValidatorAction.None && (k.Action != ValidatorAction.Mine || App.Mining.Data.Address.Length == 0));
        ConnectedButton.IsEnabled = !_busy;
        Act.IsEnabled = !_busy && (k.Action != ValidatorAction.Ask || V.Known);
        Show(ConnectedButton, k.Action == ValidatorAction.Ask || k.Bonded && connected.Length > 0 && connected == V.Owner);
        Show(Shade, k.Grey);
        Dot.Opacity = V.State == ValidatorState.Active && DateTime.Now.Millisecond >= 500 ? 0.4 : 1;
        Show(Figures, k.Bonded);
        Show(ListsPart, k.Bonded);
        Show(BondRows, k.Bonded);
        RenewHint.Text = k.RenewHint;
        AddHint.Text = k.AddHint;
        AddButton.IsEnabled = !_busy && k.CanAdd;
        bool free = !k.Bonded && V.State != ValidatorState.Locking;
        var redeem = free ? connected : V.Owner ?? "";
        if (_address != redeem) { _address = redeem; OwnerField.Text = Short(redeem); OwnerField.ToolTip = redeem.Length > 0 ? redeem : null; System.Windows.Automation.AutomationProperties.SetHelpText(OwnerField, redeem); }
        OwnerHint.Text = coming + (!free ? "Your wallet. The locked GEM come back here when you redeem them."
            : connected.Length > 0 ? (App.Mining.Data.Phone ? "The wallet on your phone." : $"Your wallet on {App.Mining.Place}.") + " The locked GEM come back here when you redeem them."
            : $"Press Connect: create or import a wallet here, use one that is on {App.Mining.Place}, or the one on your phone.");
        Show(CopyButton, redeem.Length > 0);
        // The reward has its own address. Applied, it cannot be changed by mistake.
        var reward = App.Mining.Data.Reward;
        bool open = free && connected.Length > 0;
        Show(RewardPart, open || V.RewardTo is not null && !free);
        Show(RewardButton, open);
        RewardButton.Content = reward.Length > 0 ? "Change" : "Apply";
        RewardField.IsReadOnly = !open || reward.Length > 0;
        if (!RewardField.IsReadOnly) { if ((RewardField.Text ?? "").Contains('…')) RewardField.Text = ""; }
        else if (Short(open ? reward : V.RewardTo ?? "") is var to && RewardField.Text != to) RewardField.Text = to;
        var paid = open ? reward : V.RewardTo ?? "";
        (RewardBalance.Text, coming) = Split(paid.Length == 0 || paid == redeem ? has : V.Known ? App.Wallet.BalanceOf(paid, V.Height, true) : null);
        RewardHint.Text = coming + (open ? "Gets the reward every day. It cannot be changed after the GEM are locked." : "Gets the reward every day, each part after 7 days.");
        Act.Width = k.Button.Length > 16 ? 190 : 150;
        Show(ChoicePart, free);
        var bad = ValidatorService.GemProblem(ValidatorService.ParseGem(AmountField.Text));
        AmountHint.Text = bad ?? $"At least {ValidatorService.Gems(ValidatorService.MinGem)}, in steps of {ValidatorService.StepGem}";
        AmountHint.SetResourceReference(ForegroundProperty, bad is null ? "Mute" : "Bad");
        _bonded = k.Bonded;
        if (free && App.Mining.Data.Name != _applied) { _applied = App.Mining.Data.Name; _filling = true; NameField.Text = _applied; _filling = false; }
        // The mining pool of this validator.
        bool everyone = App.Mining.Data.PoolPublic;
        PoolHint.Text = everyone ? "Everyone can join your pool and mine with you." : $"Only {(App.Mining.Remote ? App.Mining.Place : "this computer")} mines. Nobody can join.";
        PrivateButton.SetResourceReference(StyleProperty, everyone ? typeof(Button) : "Primary");
        PublicButton.SetResourceReference(StyleProperty, everyone ? "Primary" : typeof(Button));
        Show(PoolRows, everyone);
        if (PoolFee.SelectedIndex != App.Mining.Data.PoolFee) { _filling = true; PoolFee.SelectedIndex = App.Mining.Data.PoolFee; _filling = false; }
        (PoolMembers.Text, PoolState.Text, var reached) = PoolLook.Own(App.Mining);
        PoolState.SetResourceReference(ForegroundProperty, reached ? "In" : "Mute");
        Show(OpenButton, free);
        KeyHint.Text = free ? "Wallet on another PC? Save the key there, under Stake, and open it here." : "Made from your wallet. Never run it on two PCs.";
        (Locked.Text, Signed.Text, Tickets.Text) = (k.Locked, k.Signed, k.Tickets);
        AmountField.IsEnabled = Days.IsEnabled = Fee.IsEnabled = RenewChoice.IsEnabled = NameField.IsEnabled = V.State != ValidatorState.Locking;
        if (V.Info is { } v && v.GetProperty("name").GetString() is { } name && name != _shown)
        {
            // Only where the person has not typed something else.
            if ((NameField.Text ?? "") == _shown) { _filling = true; NameField.Text = name; _filling = false; }
            _shown = name;
            _nameNote = null;
        }
        ShowName();
        EachBlock.Text = k.EachBlock.Length > 0 ? k.EachBlock : "Each block";
        (MinerPart.Text, StakePart.Text) = (k.MinerPart, k.StakePart);
        (BondName.Text, FeeName.Text, OwnersName.Text) = ($"Your bond · {k.BondText}", $"Your commission · {k.CommissionText}", $"Ticket owners · {k.OwnersText}");
        (BondPart.Text, FeePart.Text, OwnersPart.Text) = (ValidatorLook.Percent(k.Bond), ValidatorLook.Percent(k.Commission), ValidatorLook.Percent(k.Owners));
        YouGet.Text = "You get " + ValidatorLook.Percent(Math.Round(k.YouGet, 1));
        double[] parts = [k.Bond, k.Commission, k.Owners];
        for (int i = 0; i < 3; i++) SplitBar.ColumnDefinitions[i].Width = new GridLength(parts[i], GridUnitType.Star);
        if (!k.Rows.SequenceEqual(_rows)) Blocks.ItemsSource = _rows = k.Rows;
        Show(None, _rows.Count == 0);
    }

    private static void Show(UIElement e, bool on) => e.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Runs one action at a time and says what went wrong.</summary>
    private async Task<bool> Try(Func<Task> what, string title)
    {
        if (_busy) return false;
        _busy = true;
        try { await what(); return true; }
        catch (Exception e) when (e is WalletException or RpcException or HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            await Host.AskAsync(title, e.Message, null);
            return false;
        }
        finally { _busy = false; Refresh(); }
    }

    private async void Pressed(object sender, RoutedEventArgs e)
    {
        switch (_action)
        {
            case ValidatorAction.Connect:
                await ConnectAsync();
                break;
            case ValidatorAction.Ask: await LockGemAsync(); break;
            case ValidatorAction.Mine:
                if (App.Mining.Data.Address.Length == 0) await Host.AskAsync("Your GEM address is missing", "Add it first, under Mine alone or Mine together. Mining pays there.", null);
                else { App.Mining.SetMode(MineMode.Validator); App.Mining.Start(); }
                break;
            case ValidatorAction.Pause: await Try(() => V.PauseAsync(true), "Pause signing"); break;
            case ValidatorAction.GoOn: await Try(() => V.PauseAsync(false), "Go on signing"); break;
        }
    }

    // ---- The wallet ----

    // Made when it is needed: this page exists before the window does.
    private static WalletPopup Popup => new(Host, App.Wallet, ValidatorHandover.KeyFile(App.WalletFolder), App.Mining.Place);

    /// <summary>One small window on top of this page: create, import or choose a wallet, or use the one on a phone.</summary>
    private async Task ConnectAsync()
    {
        string? address = null;
        bool phone = false;
        await Try(async () =>
        {
            address = await Popup.ConnectAsync();
            if (address != WalletPopup.Phone) return;
            (address, phone) = (null, true);
            using var link = await LinkAsync(null);
            if (link is not null && await Host.ShowQrAsync(link, "Connect your phone", "Open Bitgem Wallet on your phone, press Scan, and point it at this code. The phone must be in the same Wi-Fi or router as this PC." + Firewall)) address = link.Address;
        }, "Connect");
        if (address is { } a) await Try(() =>
        {
            App.Mining.SetRedeem(a, phone);
            // Mining for the same address shows the network that this validator mines.
            if (App.Mining.Data.Address.Length == 0 && !Bech32m.IsVault(a, App.Net)) { App.Mining.SetAddress(a); Host.ShowAddress(); }
            return Task.CompletedTask;
        }, "Connect");
    }

    /// <summary>The Connected button.</summary>
    private async void Connection(object sender, RoutedEventArgs e)
    {
        // A wallet with locked GEM stays the validator's wallet.
        if (V.Owner is { } owner && owner == App.Mining.Data.Redeem) { await Host.AskAsync("Connected", $"{owner}\n\nThis wallet has locked the GEM of this validator. It can be changed after the GEM are taken back.", null); return; }
        if (await Host.ChooseAsync("Connected", App.Mining.Data.Redeem, [("off", "Disconnect")]) is not null) await Try(() => { App.Mining.SetRedeem(""); RewardField.Text = ""; return Task.CompletedTask; }, "Disconnect");
    }

    private async void AddGem(object sender, RoutedEventArgs e)
    {
        if (V.Owner is not { } owner || V.KeyId is not { } id) return;
        if (App.Mining.Data.Phone && App.Mining.Data.Redeem == owner) { await Host.AskAsync("Add GEM to the lock", "This wallet is on your phone, and Bitgem Wallet there cannot add GEM yet. Import its recovery words with Connect, Import wallet, or in Bitgem Wallet on a PC.", null); return; }
        await Try(async () => { if (await Popup.AddAsync(owner, id) is > 0 and var gem) V.Added(gem); }, "Add GEM to the lock");
    }

    private async void ApplyReward(object sender, RoutedEventArgs e)
    {
        if (App.Mining.Data.Reward.Length > 0)
        {
            if (!await Host.PasswordAsync("Change the reward address")) return;
            var old = App.Mining.Data.Reward;
            App.Mining.SetReward("");
            RewardField.Text = old;
            Refresh();
            RewardField.Focus();
        }
        else await Try(() => { App.Mining.SetReward(RewardField.Text ?? ""); return Task.CompletedTask; }, "Reward address");
    }

    private async Task LockGemAsync()
    {
        // What was typed counts, also when Apply was not pressed.
        if (App.Mining.Data.Reward.Length == 0 && !await Try(() => { App.Mining.SetReward(RewardField.Text ?? ""); return Task.CompletedTask; }, "Reward address")) return;
        var (name, address) = ((NameField.Text ?? "").Trim(), App.Mining.Data.Redeem);
        if (ValidatorService.NameProblem(name) is not null) { NameField.Focus(); return; }
        if (ValidatorService.GemProblem(ValidatorService.ParseGem(AmountField.Text)) is not null) { AmountField.Focus(); return; }
        if (App.Mining.Data.Phone) { await BondOnPhoneAsync(name, address); return; }
        await Try(async () =>
        {
            await Popup.BondAsync(new(address, ChosenDays, ChosenFee, RenewChoice.IsChecked == true, name, DateTime.UtcNow, App.Mining.Data.Reward, ChosenGem));
            if (App.Mining.Data.Address.Length == 0 && !Bech32m.IsVault(address, App.Net)) { App.Mining.SetAddress(address); Host.ShowAddress(); }
        }, "Lock GEM");
    }


    /// <summary>Windows asks once, when the phone's door is opened for the first time.</summary>
    private static string Firewall => OperatingSystem.IsWindows() ? "\n\nIf Windows asks about networks, press Allow, or the phone cannot reach this PC." : "";

    private async Task BondOnPhoneAsync(string name, string address)
    {
        using var link = await LinkAsync(new(address, ChosenDays, ChosenFee, RenewChoice.IsChecked == true, name, DateTime.UtcNow, App.Mining.Data.Reward, ChosenGem));
        if (link is null || !await Host.ShowQrAsync(link, "Continue on your phone", "Press Scan in Bitgem Wallet on your phone again. It shows what you chose here, and you confirm the GEM there." + Firewall)) return;
        await Try(() => { if (App.Mining.Data.Address.Length == 0 && !Bech32m.IsVault(address, App.Net)) { App.Mining.SetAddress(address); Host.ShowAddress(); } return Task.CompletedTask; }, "Continue on your phone");
    }

    private static async Task<PhoneLink?> LinkAsync(ValidatorRequest? bond)
    {
        try { return new PhoneLink(V, bond); }
        catch (WalletException e) { await Host.AskAsync("QR code", e.Message, null); return null; }
    }

    // ---- The name ----

    private void NameTyped(object sender, TextChangedEventArgs e) { if (_filling) return; _nameNote = null; ShowName(); }

    private void AmountTyped(object sender, TextChangedEventArgs e) { if (!_filling) Refresh(); }
    /// <summary>12000 becomes 12,000 when the person leaves the field.</summary>
    private void AmountLeft(object sender, RoutedEventArgs e) { if (ValidatorService.ParseGem(AmountField.Text) is { } g) AmountField.Text = ValidatorService.Gems(g)[..^4]; }

    private void ShowName()
    {
        var text = (NameField.Text ?? "").Trim();
        var wrong = ValidatorService.NameProblem(text);
        // Applied, it cannot be changed by mistake, as the reward address.
        bool fixedName = _bonded ? !_naming && _shown.Length > 0 : _applied.Length > 0;
        NameField.IsReadOnly = fixedName;
        SaveButton.Content = fixedName ? "Change" : "Apply";
        Count.Text = $"{(NameField.Text ?? "").Length} of 24";
        NameHint.Text = wrong ?? _nameNote ?? "Everybody can see this name, and your public pool has it too. Letters, numbers, spaces and dashes.";
        NameHint.SetResourceReference(ForegroundProperty, wrong is null ? "Mute" : "Bad");
        SaveButton.IsEnabled = !_busy && NameField.IsEnabled && (fixedName || wrong is null && (_bonded ? _naming || text != _shown : text.Length > 0));
    }

    private async void SaveName(object sender, RoutedEventArgs e)
    {
        var name = (NameField.Text ?? "").Trim();
        if (NameField.IsReadOnly)
        {
            if (_bonded) _naming = true;
            else { _applied = ""; App.Mining.SetName(""); }
            _nameNote = null;
            ShowName();
            NameField.Focus();
        }
        else if (!_bonded) { if (await Try(() => { App.Mining.SetName(name); return Task.CompletedTask; }, "Validator name")) { _applied = App.Mining.Data.Name; ShowName(); } }
        else if (name == _shown) { _naming = false; ShowName(); }
        else if (await Try(() => V.NameAsync(name), "The name was not saved")) { _naming = false; _nameNote = "Sent. Everybody sees it after the next block."; ShowName(); }
    }

    // ---- The key and the address ----

    private async void OpenKey(object sender, RoutedEventArgs e) => await OpenKeyAsync();

    private async Task OpenKeyAsync()
    {
        var d = new OpenFileDialog { Filter = "Validator key|*.json", Title = "Open a validator key" };
        if (d.ShowDialog(Host) != true) return;
        var file = d.FileName;
        if (!await Host.AskAsync("Use this validator key?", "Only if no other PC uses it, or that PC is off for good. Two PCs that sign with one key lose the validator.", "Use it here")) return;
        await Try(() => V.OpenKeyAsync(file), "The key was not taken");
    }

    private async void CopyAddress(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(_address); } catch (ExternalException) { return; }
        CopyButton.Content = "Copied";
        await Task.Delay(1500);
        CopyButton.Content = "Copy";
    }

    private void ChoosePrivate(object sender, RoutedEventArgs e) { App.Mining.SetPublic(false); Refresh(); }
    private void ChoosePublic(object sender, RoutedEventArgs e) { App.Mining.SetPublic(true); Refresh(); }
    private void PoolFeeChosen(object sender, SelectionChangedEventArgs e) { if (!_filling && PoolFee.SelectedIndex >= 0) { App.Mining.SetPoolFee(PoolFee.SelectedIndex); Refresh(); } }
    private void Chosen(object sender, SelectionChangedEventArgs e) { if (!_filling) Refresh(); }

    private void PassWheel(object sender, System.Windows.Input.MouseWheelEventArgs e) => MainWindow.Wheel(sender, e);
}
