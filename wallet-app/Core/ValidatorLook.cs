// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Globalization;
using System.Text.Json;

namespace Bitgem.Wallet;

/// <summary>What the button on the card does.</summary>
public enum ValidatorAction { None, Connect, Ask, Mine, Pause, GoOn }

public sealed record ValidatorRow(string Title, string Detail, string Value, bool Counts);

/// <summary>The texts and figures of the Validator page, the same in the Windows and the Linux miner.</summary>
public sealed record ValidatorLook
{
    public string State { get; private init; } = "";
    public string Big { get; private init; } = "";
    public string Unit { get; private init; } = "";
    public string Line { get; private init; } = "";
    public string Button { get; private init; } = "";
    public ValidatorAction Action { get; private init; }
    /// <summary>The card is grey while nothing is signed.</summary>
    public bool Grey { get; private init; }
    /// <summary>The bond is in a block.</summary>
    public bool Bonded { get; private init; }
    public string Locked { get; private init; } = "";
    public string Signed { get; private init; } = "";
    public string Tickets { get; private init; } = "";
    /// <summary>Whether the bond is locked again at its end, whether that can be changed now, and what it means.</summary>
    public bool Renews { get; private init; }
    public bool CanRenew { get; private init; }
    public string RenewHint { get; private init; } = "";
    public bool CanRedeem { get; private init; }
    /// <summary>GEM can be added to the bond, and what became of the last ones.</summary>
    public bool CanAdd { get; private init; }
    public string AddHint { get; private init; } = "";
    public string RedeemHint { get; private init; } = "";
    /// <summary>All reward so far, and what became of it.</summary>
    public long Reward { get; private init; }
    public string PayLine { get; private init; } = "";
    /// <summary>The bond can be taken back now.</summary>
    public bool Free { get; private init; }
    /// <summary>GEM that redeeming now would cost.</summary>
    public long Penalty { get; private init; }
    /// <summary>In percent: the parts of the validator's reward.</summary>
    public double Bond { get; private init; }
    public double Commission { get; private init; }
    public double Owners { get; private init; }
    public double YouGet => Bond + Commission;
    public string EachBlock { get; private init; } = "";
    public string MinerPart { get; private init; } = "";
    public string StakePart { get; private init; } = "";
    public string BondText { get; private init; } = "";
    public string CommissionText { get; private init; } = "";
    public string OwnersText { get; private init; } = "";
    public IReadOnlyList<ValidatorRow> Rows { get; private init; } = [];

    public static string Span(double s) => s < 90 ? $"{Math.Max(1, s):0} s" : s < 5400 ? $"{s / 60:0} min" : s < 172800 ? $"{s / 3600:0.#} h" : $"{s / 86400:N0} days";
    /// <summary>The names of the lock times, by days.</summary>
    public static string LockName(int days) => days switch { 180 => "6 months", 365 => "1 year", _ => $"{days} days" };
    /// <summary>How much more a longer lock earns, as in the node (BOND_WEIGHT_TENTHS).</summary>
    public static string LockWeight(int days) => days switch { 30 => "x1.5", 180 => "x3", 365 => "x4", _ => "x1" };
    public static string Percent(double p) => p.ToString("0.##", CultureInfo.InvariantCulture) + "%";
    private static string Gem(long v) => v > 0 && v < Amount.Coin ? (Math.Truncate(v / (decimal)Amount.Coin * 10000) / 10000).ToString("0.0000", CultureInfo.InvariantCulture) : Amount.Short(v);

    /// <summary>Reward that the network has paid to the reward address.</summary>
    internal static long PaidOf(JsonElement v) => v.TryGetProperty("paid", out var p) ? ValidatorKeys.Ors(p) : 0;

    /// <summary>What the owner of a bond can do now, the same in the Miner and in the Wallet.</summary>
    /// <param name="v">The node's answer about the validator.</param>
    /// <param name="block">Seconds between two blocks.</param>
    public static ValidatorLook Terms(JsonElement v, int height, double block)
    {
        int end = v.GetProperty("end").GetInt32(), until = v.GetProperty("renewuntil").GetInt32();
        long bond = ValidatorKeys.Ors(v.GetProperty("bond"));
        bool open = v.GetProperty("open").GetBoolean(), renews = v.GetProperty("renew").GetBoolean(), leaving = v.GetProperty("exit").GetInt32() > 0;
        string Day(int h) => DateTime.Now.AddSeconds((h - height) * block).ToString("d MMM yyyy", CultureInfo.InvariantCulture);
        string length = LockName(v.GetProperty("days").GetInt32());
        long penalty = height + 1 < end ? bond / 100 * 5 : 0;
        int spend = v.TryGetProperty("spendfrom", out var sf) ? sf.GetInt32() : int.MaxValue;
        long paid = PaidOf(v), next = v.TryGetProperty("nextpayout", out var np) ? ValidatorKeys.Ors(np) : 0;
        return new()
        {
            Reward = ValidatorKeys.Ors(v.GetProperty("reward")) + paid,
            PayLine = !open ? "Paid with the bond"
                : (paid > 0 ? $"{Gem(paid)} GEM paid to the reward address" : "Paid to the reward address every day, each reward after 7 days")
                    + (next > 0 ? $" · next {Gem(next)} GEM in {Span((v.GetProperty("nextpayoutheight").GetInt32() - height) * block)}" : ""),
            Renews = renews, CanRenew = open && !leaving && !(renews && height + 1 > until), CanRedeem = open && !leaving, Penalty = penalty, Free = height >= spend,
            RenewHint = !open ? "This bond has a fixed end" : leaving ? "The bond is on its way back"
                : !renews ? (height >= end ? "Off. The lock has ended, redeeming is free." : $"Off. From about {Day(end)} redeeming is free.")
                : height + 1 > until ? $"Too late to stop. Locks again for {length} on about {Day(end)}." : $"Locks again for {length} on about {Day(end)}. You can stop it until {Day(until)}.",
            RedeemHint = !open ? $"Free on about {Day(end)}" : leaving ? (height >= spend ? "Free now" : $"Free on about {Day(spend)}") + (ValidatorKeys.Ors(v.GetProperty("penalty")) is > 0 and var lost ? $", less {Amount.Short(lost)} GEM" : "")
                : penalty > 0 ? $"Now it costs 5%, {Amount.Short(penalty)} GEM. Takes 7 days." : "Free now. Takes 7 days.",
            Locked = $"{Amount.Short(bond).Replace(".00", "")} GEM · " + (leaving ? "redeemed" : height >= end ? "lock ended" : Span((end - height) * block) + " left"),
        };
    }

    /// <param name="commission">The commission chosen on the page, for the preview before the bond.</param>
    /// <param name="days">The lock time chosen there.</param>
    /// <param name="connected">A wallet has given the validator address.</param>
    /// <param name="gem">The GEM to lock chosen there.</param>
    /// <param name="has">What the connected wallet has, when that is known.</param>
    public static ValidatorLook Of(ValidatorService s, double commission, int days, bool connected = false, int gem = ValidatorService.MinGem, GemBalance? has = null)
    {
        var amount = ValidatorService.Gems(gem);
        var look = new ValidatorLook();
        double block = s.Net.BlockSeconds;
        if (s.Stake is { } stake)
        {
            long all = ValidatorKeys.Ors(stake.GetProperty("blockreward")), miner = ValidatorKeys.Ors(stake.GetProperty("minerreward"));
            look = look with { EachBlock = $"Each block · {Gem(all)} GEM", MinerPart = $"{Gem(miner)} GEM", StakePart = $"{Gem(all - miner)} GEM" };
        }
        if (s.Info is not { } v)
        {
            look = look with { Bond = 100, BondText = $"{amount} {LockWeight(days)}", CommissionText = Percent(commission) + " of the tickets' part", OwnersText = "No tickets yet" };
            if (s.State == ValidatorState.Locking)
                return look with { State = "Locking", Big = s.SentGem is { } sent ? $"{sent / Amount.Coin:N0}" : amount[..^4], Unit = "GEM", Line = "Sent from your wallet. It is locked once it is in a block." };
            // A wallet can be connected before the node is there; the GEM are locked only with it.
            look = look with { State = s.Problem ?? (s.Known ? "Not a validator yet" : "Waiting for the Bitgem node"), Big = amount[..^4], Unit = "GEM" };
            if (!connected)
                return look with
                {
                    Line = "First connect the wallet that locks them", Button = "Connect", Action = ValidatorAction.Connect,
                };
            return look with
            {
                Line = has is { } own && own.Available < gem * Amount.Coin + ValidatorService.FeeMoney
                    ? $"Your wallet needs {ValidatorService.Gems(gem + (int)(ValidatorService.FeeMoney / Amount.Coin))} and a small network fee, and has {Amount.Short(own.Available)} GEM"
                    : "Locked from your wallet, comes back to your validator address",
                Button = $"Lock {amount}", Action = ValidatorAction.Ask,
            };
        }

        int height = s.Height, end = v.GetProperty("end").GetInt32();
        long bond = ValidatorKeys.Ors(v.GetProperty("bond")), tickets = v.GetProperty("tickets").GetInt64();
        long signed = v.GetProperty("signed").GetInt64(), missed = v.GetProperty("missed").GetInt64();
        double fee = v.GetProperty("commission").GetDouble();
        int mined = v.GetProperty("mineduntil").GetInt32();
        int spend = v.TryGetProperty("spendfrom", out var sf) ? sf.GetInt32() : int.MaxValue;
        bool started = s.Stake is { } st && st.GetProperty("started").GetBoolean();
        var (b, c, o) = ValidatorService.Split(v.GetProperty("bondweight").GetInt64(), v.GetProperty("weight").GetInt64(), fee);
        var terms = Terms(v, height, block);
        long added = v.TryGetProperty("added", out var ad) ? ValidatorKeys.Ors(ad) : 0;
        look = terms with
        {
            CanAdd = terms.CanRedeem && !v.GetProperty("removed").GetBoolean() && s.Adding == 0,
            AddHint = s.Adding > 0 ? $"{ValidatorService.Gems(s.Adding)} sent, waiting for a block."
                : added > 0 ? $"{Amount.Short(added)} GEM count from about block {v.GetProperty("addedcounts").GetInt32():N0}, in {Span((v.GetProperty("addedcounts").GetInt32() - height) * block)}."
                : "Counts after one day. The lock time begins again.",
            Big = $"+ {Gem(terms.Reward)}", Unit = "GEM", Line = terms.PayLine,
            EachBlock = look.EachBlock, MinerPart = look.MinerPart, StakePart = look.StakePart,
            Bonded = true, Bond = b, Commission = c, Owners = o,
            BondText = $"{Amount.Short(bond)} GEM {LockWeight(v.GetProperty("days").GetInt32())}", CommissionText = $"{Percent(fee)} of the tickets' part", OwnersText = tickets == 0 ? "No tickets yet" : $"{tickets:N0} ticket{(tickets == 1 ? "" : "s")}",
            Signed = signed + missed == 0 ? "None yet" : $"{signed:N0} of {signed + missed:N0} · {100.0 * signed / (signed + missed):0.#}%",
            Tickets = $"{tickets:N0} · {Amount.Short(ValidatorKeys.Ors(v.GetProperty("ticketgem")))} GEM",
            Rows = [.. s.Rows.Select(r => new ValidatorRow($"Block {r.Height:N0}", r.Final switch { null => "Waiting for the other validators", true => "Final", _ => "Did not become final" }, r.Reward > 0 ? $"+ {Gem(r.Reward)} GEM" : "", r.Final != false))],
        };
        look = s.State switch
        {
            ValidatorState.Active => look with { State = $"Active · signing block {(height / 12 + 1) * 12:N0}", Button = "Pause signing", Action = ValidatorAction.Pause, Line = started ? look.Line : "No rewards yet: the network needs more locked GEM before blocks become final" },
            ValidatorState.NotMining => look with { State = "Not signing · a validator has to mine", Grey = true, Button = "Start mining", Action = ValidatorAction.Mine },
            ValidatorState.Waiting when height >= s.ActiveFrom && height > mined => look with { State = "Waiting for a block that pays this validator, which shows that you mine", Button = "Pause signing", Action = ValidatorAction.Pause },
            ValidatorState.Waiting => look with { State = height < s.ActiveFrom ? $"Waiting · signing begins at about block {s.ActiveFrom:N0}, in {Span((s.ActiveFrom - height) * block)}" : "Waiting to be chosen for the next final block", Button = "Pause signing", Action = ValidatorAction.Pause },
            ValidatorState.Paused => look with { State = "Paused · missed blocks earn nothing", Grey = true, Button = "Go on signing", Action = ValidatorAction.GoOn },
            ValidatorState.Watching => look with { State = "Restored key · checking for about 2 hours that no other computer signs with it", Grey = true },
            ValidatorState.Elsewhere => look with { State = "Another computer signs with this key. Two at once would lose the validator.", Grey = true },
            ValidatorState.Removed => look with { State = "Removed for signing two blocks at once · redeem the bond in Bitgem Wallet", Grey = true },
            ValidatorState.Ending => look with { State = $"Last days of the lock · bond free in {Span((end - height) * block)}", Grey = true },
            ValidatorState.Redeeming => look with { State = $"Redeeming · the bond is free in {Span((spend - height) * block)}", Grey = true },
            ValidatorState.Unlocked => look with { State = "The bond is free · take it back in Bitgem Wallet, under Stake", Grey = true },
            _ => look,
        };
        return s.Problem is { } p ? look with { State = p, Grey = true } : look;
    }
}
