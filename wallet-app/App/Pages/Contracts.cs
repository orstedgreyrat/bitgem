// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.IO;
using System.Net.Http;
using System.Numerics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Bitgem.Wallet.App.Pages;

/// <summary>The smart contracts of the open wallet: its account, its tokens and its calls (docs/CONTRACTS.md).</summary>
public partial class ContractsPage : UserControl, IRefresh
{
    private DateTime _loaded;
    private int _block = -1;
    private bool _loading;

    public ContractsPage()
    {
        InitializeComponent();
        MainWindow.Label(CopyButton, "Copy", "Copy");
        Loaded += (_, _) => _ = LoadAsync();
    }

    public void Refresh()
    {
        if (App.Session.Current is not { } w) return;
        Back.Color = w.Info.Color;
        // Again when a new block came, and every half minute.
        var block = App.Session.Service?.Status?.Blocks ?? 0;
        if (block != _block || DateTime.UtcNow - _loaded > TimeSpan.FromSeconds(30)) { _block = block; _ = LoadAsync(); }
    }

    private async Task LoadAsync()
    {
        var s = App.Session;
        if (_loading || s.Current is not { } w || s.Contracts is not { } c || !s.NodeReady || !w.Ready) return;
        _loading = true;
        try
        {
            var account = c.Account(w);
            Account.Text = account;
            var (balance, _, _, _) = await c.AccountAsync(account);
            Balance.Text = s.Settings.HideBalances ? "••••••" : Amount.Format(balance) + " GEM";

            // A wallet of many addresses signs with its first one, which needs a coin of its own.
            var key = ContractService.KeyAddress(w);
            var coins = await s.Node.CallAsync("listunspent", w.Info.Id, default, 0, 9999999, new[] { key });
            var hasKeyCoin = coins.GetArrayLength() > 0;
            Notice.Visibility = hasKeyCoin ? Visibility.Collapsed : Visibility.Visible;
            NoticeText.Text = "The contract account signs with the key of your first address, which has no coin yet. Put a little GEM there first; it is ready after the next block.";
            MoveIn.IsEnabled = MoveOut.IsEnabled = CallButton.IsEnabled = hasKeyCoin;

            var states = new List<CallState>();
            foreach (var n in w.Info.Calls.Take(30)) states.Add(await c.StateAsync(n));
            // Tokens that the calls touched or made are shown by themselves.
            var found = states.SelectMany(ContractService.TokensIn).Concat(states.Where(x => x.Created is not null).Select(x => x.Created!)).Distinct().ToList();
            foreach (var contract in found.Where(f => !w.Info.GemTokens.Any(t => t.Contract == f)))
                if (await c.TokenAsync(account, contract) is { } t) w.Info.GemTokens.Add(t);

            Tokens.Children.Clear();
            foreach (var t in w.Info.GemTokens)
            {
                var v = await c.TokenBalanceAsync(account, t.Contract);
                Tokens.Children.Add(TokenRow(t, v is null ? "-" : s.Settings.HideBalances ? "••••" : $"{Abi.Format(v.Value, t.Decimals)} {t.Symbol}"));
            }
            if (Tokens.Children.Count == 0) Tokens.Children.Add(Empty("No tokens yet. Tokens you get from your own calls appear here; others you can add."));

            Calls.Children.Clear();
            foreach (var x in states) Calls.Children.Add(CallRow(x));
            if (Calls.Children.Count == 0) Calls.Children.Add(Empty("No calls yet."));
            _loaded = DateTime.UtcNow;
        }
        catch (Exception x) when (x is RpcException or HttpRequestException or IOException or WalletException)
        {
            NoticeText.Text = x.Message;
            Notice.Visibility = Visibility.Visible;
        }
        finally { _loading = false; }
    }

    private static TextBlock Empty(string text)
    {
        var t = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "Mute");
        return t;
    }

    private static string Short(string a) => a.Length > 12 ? $"{a[..6]}…{a[^4..]}" : a;

    private Border TokenRow(GemToken t, string balance)
    {
        var icon = TokenIcons.Make(t, 30);
        var name = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = t.Name, TextTrimming = TextTrimming.CharacterEllipsis } } };
        var sub = new TextBlock { Text = $"{t.Symbol} · BIT-44 · {Short(t.Contract)}", FontSize = 12 };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "Mute");
        name.Children.Add(sub);
        var value = new TextBlock { Text = balance, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), Typography = { NumeralAlignment = FontNumeralAlignment.Tabular } };
        var send = new Button { Content = "Send", Style = (Style)FindResource("Link"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(send, $"Send {t.Symbol}");
        send.Click += (_, _) => { CallPage.Start = CallKind.Call; CallPage.StartContract = t.Contract; App.Shell.Go("Call"); };
        DockPanel.SetDock(icon, Dock.Left);
        DockPanel.SetDock(send, Dock.Right);
        DockPanel.SetDock(value, Dock.Right);
        return Row(new DockPanel { Children = { icon, send, value, name } });
    }

    private static Border Row(UIElement child)
    {
        var b = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 9, 0, 9), Child = child };
        b.SetResourceReference(Border.BorderBrushProperty, "Line");
        return b;
    }

    private Border CallRow(CallState x)
    {
        var (word, color) = x.Status switch
        {
            "success" => ("Worked", "In"),
            "waiting" => ("Waiting", "Warn"),
            "gone" => ("Not in the chain", "Bad"),
            "no deposit" => ("Failed: no deposit", "Bad"),
            _ => ("Failed, GEM kept", "Bad"),
        };
        var detail = x.InBlock ? $"Block {x.Height} · {x.GasUsed:#,##0} gas" : x.Status == "waiting" ? "Waiting for a block" : "Dropped; nothing was spent";
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { new TextBlock { Text = x.Note.Text, TextTrimming = TextTrimming.CharacterEllipsis } } };
        var sub = new TextBlock { Text = detail, FontSize = 12 };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "Mute");
        text.Children.Add(sub);
        var state = new TextBlock { Text = word, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        state.SetResourceReference(TextBlock.ForegroundProperty, color);
        DockPanel.SetDock(state, Dock.Right);
        var row = Row(new DockPanel { Children = { state, text } });
        row.ToolTip = x.Note.TxId;
        return row;
    }

    private void Copy(object sender, RoutedEventArgs e) { try { Clipboard.SetText(Account.Text); } catch (System.Runtime.InteropServices.ExternalException) { } }
    private void ToMoveIn(object sender, RoutedEventArgs e) { CallPage.Start = CallKind.MoveIn; App.Shell.Go("Call"); }
    private void ToMoveOut(object sender, RoutedEventArgs e) { CallPage.Start = CallKind.MoveOut; App.Shell.Go("Call"); }
    private void ToCall(object sender, RoutedEventArgs e) { CallPage.Start = CallKind.Call; App.Shell.Go("Call"); }

    private async void PrepareKey(object sender, RoutedEventArgs e)
    {
        var s = App.Session;
        if (s.Current is not { } w || s.Service is not { } service) return;
        Prepare.IsEnabled = false;
        try
        {
            var plan = await service.PlanAsync(w, ContractService.KeyAddress(w), Amount.Coin / 10);
            await service.SendAsync(w, plan, "For the contract account");
            NoticeText.Text = "Sent. The contract account is ready after the next block.";
            _ = s.RefreshAsync();
        }
        catch (Exception x) when (x is WalletException or RpcException or HttpRequestException or IOException) { App.Shell.Tell("Not sent", x.Message); }
        finally { Prepare.IsEnabled = true; }
    }

    private void AddToken(object sender, RoutedEventArgs e)
    {
        var s = App.Session;
        if (s.Current is not { } w || s.Contracts is not { } c) return;
        var box = new TextBox { FontFamily = (FontFamily)FindResource("Mono"), MaxLength = 42, Tag = "0x..." };
        System.Windows.Automation.AutomationProperties.SetName(box, "Contract address");
        var body = new StackPanel { Children = { new TextBlock { Text = "The address of the token contract. Only add tokens you know: anybody can make a token with any name.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) }, box } };
        App.Shell.ShowDialog("Add a token", body, "Add", async () =>
        {
            var contract = ContractService.CheckAccount(box.Text);
            if (w.Info.GemTokens.Any(t => t.Contract == contract)) throw new WalletException("This token is already in the list.");
            var t = await c.TokenAsync(c.Account(w), contract) ?? throw new WalletException("This contract is not a BIT-44 token (it has no symbol and decimals).");
            w.Info.GemTokens.Add(t);
            try { s.Vault!.Save(); } catch (IOException) { }
            _loaded = default;
            _ = LoadAsync();
            return true;
        });
    }
}

/// <summary>Token pictures: never on the chain, only a link in the token (contractURI) to a small file.</summary>
public static class TokenIcons
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly Dictionary<string, ImageSource?> Cache = [];
    private const int MaxBytes = 256 * 1024;

    public static FrameworkElement Make(GemToken t, double size)
    {
        var letters = new string(t.Symbol.Where(char.IsLetterOrDigit).Take(2).ToArray()).ToUpperInvariant();
        var text = new TextBlock { Text = letters.Length == 0 ? "?" : letters, FontSize = size * 0.38, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var circle = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center, Children = { new Ellipse(), text } };
        ((Ellipse)circle.Children[0]).SetResourceReference(Shape.FillProperty, "Soft");
        if (t.Link is null) return circle;
        if (Cache.TryGetValue(t.Contract, out var known))
        {
            if (known is not null) circle.Children.Add(Picture(known, size));
            return circle;
        }
        _ = LoadAsync(t, size, circle);
        return circle;
    }

    private static Ellipse Picture(ImageSource image, double size) => new() { Width = size, Height = size, Fill = new ImageBrush(image) { Stretch = Stretch.UniformToFill } };

    private static async Task LoadAsync(GemToken t, double size, Grid circle)
    {
        ImageSource? image = null;
        try
        {
            var meta = await FetchAsync(t.Link!);
            using var doc = JsonDocument.Parse(meta);
            if (doc.RootElement.TryGetProperty("image", out var i) && i.GetString() is { Length: > 0 } link)
            {
                var bytes = await FetchAsync(link);
                var b = new BitmapImage();
                b.BeginInit();
                b.CacheOption = BitmapCacheOption.OnLoad;
                b.DecodePixelWidth = 96;
                b.StreamSource = new MemoryStream(bytes);
                b.EndInit();
                b.Freeze();
                image = b;
            }
        }
        catch (Exception x) when (x is HttpRequestException or TaskCanceledException or IOException or JsonException or NotSupportedException or InvalidOperationException or ArgumentException or FormatException or WalletException) { }
        Cache[t.Contract] = image;
        if (image is not null) circle.Children.Add(Picture(image, size));
    }

    /// <summary>A small file from ipfs://, https:// or http://. A "#sha256=..." at the end must match its bytes.</summary>
    private static async Task<byte[]> FetchAsync(string link)
    {
        var hash = "";
        if (link.IndexOf("#sha256=", StringComparison.OrdinalIgnoreCase) is var at and >= 0) (link, hash) = (link[..at], link[(at + 8)..].Trim().ToLowerInvariant());
        if (link.StartsWith("ipfs://", StringComparison.OrdinalIgnoreCase)) link = "https://ipfs.io/ipfs/" + link[7..].TrimStart('/');
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http")) throw new WalletException("not a link");
        using var r = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead);
        r.EnsureSuccessStatusCode();
        if (r.Content.Headers.ContentLength > MaxBytes) throw new WalletException("too large");
        await using var stream = await r.Content.ReadAsStreamAsync();
        var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int n;
        while ((n = await stream.ReadAsync(chunk)) > 0)
        {
            buffer.Write(chunk, 0, n);
            if (buffer.Length > MaxBytes) throw new WalletException("too large");
        }
        var bytes = buffer.ToArray();
        if (hash.Length > 0 && Convert.ToHexStringLower(SHA256.HashData(bytes)) != hash) throw new WalletException("changed");
        return bytes;
    }
}

/// <summary>Move GEM in, move them out, or call a contract. The node always tries the call first.</summary>
public partial class CallPage : UserControl, IRefresh
{
    public static CallKind Start { get; set; } = CallKind.Call;
    /// <summary>A contract to fill in when the page opens, as from the Send of a token.</summary>
    public static string? StartContract { get; set; }
    private CallKind _kind = Start;
    private readonly DispatcherTimer _typing = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly FeePicker _fees = new(FeeKind.Gem);
    private CallPlan? _plan;
    private GemToken? _token;
    private string? _tokenFor;
    private bool _filling;
    private string _does = "";
    private int _round;

    public CallPage()
    {
        InitializeComponent();
        _typing.Tick += async (_, _) => { _typing.Stop(); await PlanAsync(); };
        Unloaded += (_, _) => _typing.Stop();
        _fees.Changed += Again;
        FeeHost.Content = _fees;
        foreach (var (k, text) in new[] { (CallKind.MoveIn, "Move in"), (CallKind.MoveOut, "Move out"), (CallKind.Call, "Call") })
        {
            var b = new Button { Style = (Style)FindResource("Chip"), Content = text, Margin = new Thickness(0, 0, 8, 0) };
            b.Click += (_, _) => { _kind = k; Show(); Again(); };
            Kinds.Children.Add(b);
        }
        Loaded += async (_, _) =>
        {
            try { if (App.Session.Service is { } service && App.Session.NodeReady) { var (rates, quiet) = await service.RatesAsync(); _fees.Show(rates, quiet); } }
            catch (Exception x) when (x is WalletException or RpcException or HttpRequestException or IOException) { Error.Text = x.Message; }
        };
        Show();
        Clear();
        if (StartContract is { } start) { StartContract = null; Contract.Text = start; }
    }

    public void Refresh() { }

    private void Show()
    {
        foreach (Button b in Kinds.Children) b.Tag = (string)b.Content == (_kind switch { CallKind.MoveIn => "Move in", CallKind.MoveOut => "Move out", _ => "Call" }) ? "on" : null;
        Heading.Text = _kind switch { CallKind.MoveIn => "Move GEM in", CallKind.MoveOut => "Move GEM out", _ => "Call a contract" };
        CallArea.Visibility = _kind == CallKind.Call ? Visibility.Visible : Visibility.Collapsed;
        ValueLabel.Text = _kind == CallKind.Call ? "GEM to send with it" : "Amount";
        SumValueName.Text = _kind == CallKind.Call ? "GEM sent with it" : "Amount";
        ValueHint.Text = _kind switch
        {
            CallKind.MoveIn => "From this wallet into the contract account. A new account keeps 0.01 GEM as its deposit.",
            CallKind.MoveOut => "From the contract account back to your first address, as a coin in the next block.",
            _ => "Usually 0. They come from the contract account.",
        };
        ShowAction();
    }

    private void ShowAction()
    {
        var token = _token is not null && _kind == CallKind.Call;
        var choice = Action.SelectedItem as string ?? "";
        TokenArea.Visibility = token && choice is "transfer" or "approve" ? Visibility.Visible : Visibility.Collapsed;
        DataArea.Visibility = !token || choice == "other" ? Visibility.Visible : Visibility.Collapsed;
        ToLabel.Text = choice == "approve" ? "Allowed account" : "To";
        DataLabel.Text = Contract.Text.Trim().Length == 0 ? "Contract code (hex)" : "Data (hex)";
    }

    private void Clear()
    {
        _round++;
        _plan = null;
        Ok.IsEnabled = false;
        SumDoes.Text = SumValue.Text = SumGas.Text = SumFee.Text = SumTotal.Text = "-";
        Tried.Visibility = Visibility.Collapsed;
        Error.Text = "";
    }

    private void Again() { Clear(); _typing.Stop(); _typing.Start(); }
    private void Changed(object sender, TextChangedEventArgs e) => Again();
    private void ActionChanged(object sender, SelectionChangedEventArgs e) { if (_filling) return; ShowAction(); Again(); }

    private async Task FindTokenAsync(ContractService c, OpenWallet w, string contract)
    {
        if (_tokenFor == contract) return;
        _tokenFor = contract;
        _token = contract.Length == 0 ? null : w.Info.GemTokens.FirstOrDefault(t => t.Contract == contract) ?? await c.TokenAsync(c.Account(w), contract);
        _filling = true;
        Action.Items.Clear();
        if (_token is not null) { Action.Items.Add("transfer"); Action.Items.Add("approve"); Action.Items.Add("other"); Action.SelectedIndex = 0; }
        else { Action.Items.Add(contract.Length == 0 ? "make a new contract" : "call with data"); Action.SelectedIndex = 0; }
        _filling = false;
        ContractHint.Text = _token is null ? "" : $"{_token.Name} ({_token.Symbol})";
        TokenUnit.Text = _token?.Symbol ?? "";
        ShowAction();
    }

    private async Task PlanAsync()
    {
        var round = _round;
        var s = App.Session;
        if (s.Current is not { } w || s.Contracts is not { } c || !s.NodeReady) return;
        try
        {
            var value = Value.Text.Trim().Length == 0 ? 0 : Amount.Parse(Value.Text);
            var to = "";
            byte[] input = [];
            if (_kind == CallKind.Call)
            {
                var contract = Contract.Text.Trim().ToLowerInvariant();
                if (contract.Length > 0 && !ContractService.IsAccount(contract)) { if (contract.Length >= 42) ContractHint.Text = "A contract address is 0x and 40 letters 0-9 and a-f."; return; }
                await FindTokenAsync(c, w, contract);
                if (round != _round) return;
                to = contract;
                var choice = Action.SelectedItem as string ?? "";
                if (_token is not null && choice is "transfer" or "approve")
                {
                    if (TokenTo.Text.Trim().Length == 0 || TokenAmount.Text.Trim().Length == 0) return;
                    var who = ContractService.CheckAccount(TokenTo.Text);
                    var amount = Abi.Parse(TokenAmount.Text, _token.Decimals);
                    input = Abi.Call($"{choice}(address,uint256)", Abi.Address(who), Abi.Uint(amount));
                    var have = await c.TokenBalanceAsync(c.Account(w), _token.Contract);
                    TokenHint.Text = have is null ? "" : $"{Abi.Format(have.Value, _token.Decimals)} {_token.Symbol} in your contract account";
                    _does = $"{_token.Symbol} · {choice} {Abi.Format(amount, _token.Decimals)}";
                }
                else
                {
                    var hex = Data.Text.Trim().Replace(" ", "").Replace("\n", "").Replace("\r", "");
                    if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
                    if (hex.Length % 2 != 0 || !hex.All(Uri.IsHexDigit)) throw new WalletException("The data must be hex: pairs of 0-9 and a-f.");
                    if (contract.Length == 0 && hex.Length == 0) return;
                    input = Convert.FromHexString(hex);
                    _does = contract.Length == 0 ? "Make a new contract" : _token is not null ? $"{_token.Symbol} · call" : $"Call {contract[..6]}…{contract[^4..]}";
                }
            }
            else
            {
                if (Value.Text.Trim().Length == 0) return;
                _does = _kind == CallKind.MoveIn ? $"Move in {Amount.Format(value).TrimEnd('0').TrimEnd('.')} GEM" : $"Move out {Amount.Format(value).TrimEnd('0').TrimEnd('.')} GEM";
            }
            if (!_fees.Known) return;
            var rate = _fees.Rate ?? throw new WalletException(_fees.Problem);
            var plan = await c.PlanAsync(w, _kind, to, input, value, rate);
            if (round != _round) return;
            _plan = plan;
            SumDoes.Text = _does;
            SumValue.Text = Amount.Format(_kind == CallKind.MoveIn ? plan.GemIn : plan.Value) + " GEM";
            SumGas.Text = Amount.Format(plan.GasFee) + " GEM";
            SumFee.Text = Amount.Format(plan.SizeFee) + " GEM";
            SumTotal.Text = Amount.Format(plan.Fee) + " GEM";
            var t = plan.Tried;
            var deposit = t.Deposit > 0 ? $"Storage deposit {Amount.Format(t.Deposit)} GEM." : t.Deposit < 0 ? $"{Amount.Format(-t.Deposit)} GEM of deposit come back." : "No storage deposit.";
            var made = t.Created is not null ? $" Makes the contract {t.Created}." : "";
            ShowTried(true, $"Tried first: it works. Uses about {t.GasUsed:#,##0} gas (limit set to {plan.GasLimit:#,##0}). {deposit}{made} Nothing was sent yet.");
            Ok.IsEnabled = true;
        }
        catch (NeedsKeyCoinException x) { if (round == _round) Error.Text = x.Message; }
        catch (WalletException x) { if (round == _round) ShowTried(false, x.Message); }
        catch (Exception x) when (x is RpcException or HttpRequestException or IOException) { if (round == _round) Error.Text = x.Message; }
    }

    private void ShowTried(bool ok, string text)
    {
        Tried.Visibility = Visibility.Visible;
        Tried.SetResourceReference(Border.BackgroundProperty, ok ? "Soft" : "WarnBg");
        TriedText.SetResourceReference(TextBlock.ForegroundProperty, ok ? "Ink" : "Warn");
        TriedText.Text = text;
    }

    private void Review(object sender, RoutedEventArgs e)
    {
        var s = App.Session;
        if (s.Current is not { } w || s.Contracts is not { } c || _plan is not { } plan) return;
        var does = _does;
        var ask = s.Settings.AskBeforeSending;
        var box = new PasswordBox();
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = plan.To.Length == 0 ? "A new contract" : plan.To, FontFamily = (FontFamily)FindResource("Mono"), FontSize = 13, TextWrapping = TextWrapping.Wrap });
        body.Children.Add(new TextBlock { Text = $"Fee at most {Amount.Format(plan.Fee)} GEM; unused gas comes back to the contract account.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) });
        if (ask)
        {
            body.Children.Add(new TextBlock { Text = "App password", Style = (Style)FindResource("Label"), Margin = new Thickness(0, 16, 0, 6) });
            body.Children.Add(box);
        }
        body.Children.Add(new TextBlock { Text = "A sent call cannot be taken back.", Style = (Style)FindResource("Hint"), Margin = new Thickness(0, 12, 0, 0) });
        App.Shell.ShowDialog($"{does}?", body, "Send call", async () =>
        {
            if (ask) await MainWindow.CheckPasswordAsync(box.Password);
            try { await c.SendAsync(w, plan, does); }
            catch (Exception x) when (x is RpcException or HttpRequestException or IOException) { throw new WalletException(x.Message); }
            _ = s.RefreshAsync();
            var wait = Session.Net.Practice ? "On the practice network the next block follows after a few seconds." : "It runs in the next block, usually within 5 minutes.";
            App.Shell.ShowDialog("Call sent", new TextBlock { Text = wait, TextWrapping = TextWrapping.Wrap }, "Done", () => { App.Shell.Go("Contracts"); return Task.FromResult(false); }, null);
            return false;
        });
    }

    private void Cancel(object sender, RoutedEventArgs e) => App.Shell.Go("Contracts");
}
