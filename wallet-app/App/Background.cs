// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace Bitgem.Wallet.App;

/// <summary>For the tests (option --background): the window is beside the screen and never takes the focus from the person at the computer.</summary>
internal static class Background
{
    private const int Cbt = 5, Activate = 5, SetFocus = 9, EnterOnRow = 0x8001;
    private delegate nint Hook(int code, nint w, nint l);
    private static readonly Hook Refuse = (code, w, l) => code is Activate or SetFocus ? 1 : CallNextHookEx(0, code, w, l);
    [DllImport("user32.dll")] private static extern nint SetWindowsHookExW(int kind, Hook hook, nint module, uint thread);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint w, nint l);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    public static void Apply(Window window)
    {
        SetWindowsHookExW(Cbt, Refuse, 0, GetCurrentThreadId());
        (window.WindowStartupLocation, window.Left, window.Top, window.ShowActivated) = (WindowStartupLocation.Manual, -20000, 0, false);
        window.SourceInitialized += (_, _) =>
        {
            var source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle)!;
            // Keys need the focus, so a test sends this message for Enter on the chosen line of a list.
            source.AddHook((nint _, int message, nint _, nint _, ref bool handled) =>
            {
                if (message != EnterOnRow) return 0;
                handled = true;
                Lists(window).FirstOrDefault(l => l.IsVisible && l.SelectedItem is not null)?.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Enter) { RoutedEvent = Keyboard.KeyDownEvent });
                return 0;
            });
        };
    }

    private static IEnumerable<ListBox> Lists(DependencyObject at)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(at); i++)
        {
            var child = VisualTreeHelper.GetChild(at, i);
            if (child is ListBox list) yield return list;
            foreach (var l in Lists(child)) yield return l;
        }
    }
}
