// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

namespace Bitgem.Wallet.App;

/// <summary>An on and off switch. Flipped is also called when a screen reader or the keyboard does it, unlike Click.</summary>
public sealed class Switch : System.Windows.Controls.Primitives.ToggleButton
{
    public event Action? Flipped;
    public Switch() => SetResourceReference(StyleProperty, "Switch");
    protected override void OnToggle() { base.OnToggle(); Flipped?.Invoke(); }
}
