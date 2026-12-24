// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

namespace Bitgem.Wallet;

/// <summary>Bitgem Miner VPS: the words of the card "Your VPS" under Settings, and the questions about the server. The same in both windows.</summary>
public sealed class VpsPopup(IPopup ui, Vps vps)
{
    public string Computer => vps.Connected ? vps.Computer : vps.Problem ?? "Connecting";
    public string State => vps.Connected ? "Connected" : "Not connected";
    public string Engine => !vps.Connected ? "Seen when it is connected" : vps.Older ? "Another version than this app" : "Same version as this app";

    /// <summary>The way back in for somebody who forgot the app password: who has the server may choose a new one.</summary>
    public Task<bool> ForgotAsync() => ui.ShowAsync("Delete the app password?", $"Sign in to {vps.Name} as {vps.Data.User} to delete the app password there, then choose a new one. Mining, your addresses and your wallet stay as they are.{(vps.Data.OwnKey ? $" You connected with the key that this app made. Its file is {vps.KeyPath}" : "")}",
        [new(PopupKind.Password, "Password of the server"), new(PopupKind.File, "Or use an SSH key file")], "Sign in", (t, stop) => vps.ForgetLockAsync(t[0], t[1], stop));

    public Task UpdateAsync() => ui.ShowAsync("Update the engine?", "The VPS stops for a moment and then goes on with the engine of this app.", [], "Update", (_, stop) => vps.UpdateAsync(ui.Tell, stop), true);

    /// <summary>Without the app password: it can only lead to the same VPS, which asks for that itself.</summary>
    public Task<bool> ChangeAddressAsync() => ui.ShowAsync("Change the address?", "Type the address that your VPS has now, as your provider shows it. Mining there and all settings stay. The app accepts only the same VPS.",
        [new(PopupKind.Line, "Server address", vps.Name)], "Change address", (t, stop) => vps.ChangeAddressAsync(t[0], ui.Tell, stop));

    public Task ChangeKeyAsync() => vps.Connected
        ? ui.ShowAsync("Change the SSH key?", $"The app makes a new key, tries it on {vps.Name} and then removes the old one there. Mining goes on. If you pasted the old key at your provider, delete it there too.",
            [new(PopupKind.Password, "App password")], "Change key", async (t, stop) => { await vps.Lock.OpenAsync(t[0]); await vps.ChangeKeyAsync(ui.Tell, stop); })
        : ui.ShowAsync("Change the SSH key?", $"{vps.Name} does not answer. Try again when it is connected.", [], "Close", (_, _) => Task.CompletedTask);

    /// <summary>Asks for the app password, because the wallet there is deleted too.</summary>
    public async Task RemoveAsync()
    {
        if (vps.Connected)
            await ui.ShowAsync("Remove this VPS?", $"Everything of Bitgem Miner on {vps.Name} is deleted: the engine, the blocks, the wallet and the validator key. Without your recovery words, GEM in that wallet are lost.",
                [new(PopupKind.Password, "App password")], "Remove", async (t, _) => { await vps.Lock.OpenAsync(t[0]); await vps.RemoveAsync(ui.Tell); }, true);
        else await LeaveAsync();
    }

    public Task LeaveAsync() => ui.ShowAsync("Forget this VPS?", $"{vps.Name} does not answer. If it still runs, it goes on mining to your address. You can connect it again later.", [], "Forget", (_, _) => { vps.Forget(); return Task.CompletedTask; }, true);
}
