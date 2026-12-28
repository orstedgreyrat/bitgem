// Copyright (c) 2026-present The Bitgem developers
// Distributed under the MIT software license, see the accompanying
// file COPYING or https://opensource.org/license/mit/.

using System.Windows;
using System.Windows.Controls;
using Bitgem.Wallet;

namespace Bitgem.Miner;

/// <summary>How hard the threads work, and the rests.</summary>
public partial class CpuPart : UserControl
{
    private bool _filling = true;
    private MiningService? _of;

    public CpuPart()
    {
        InitializeComponent();
        Rests.Flipped += () => SaveRests();
        _filling = false;
    }

    /// <summary>Shows what the service has now. Call it now and then: a VPS may tell it later.</summary>
    public void Show(MiningService m)
    {
        // Not under the mouse of the person.
        if (_of == m && (Steady.IsMouseCaptureWithin || From.IsMouseCaptureWithin || To.IsMouseCaptureWithin || Kind.IsDropDownOpen || After.IsDropDownOpen || For.IsDropDownOpen)) return;
        _of = m;
        _filling = true;
        var d = m.Data;
        bool random = d.CpuRandom && !m.Remote;
        // A rented server works steadily: what wears it out is not the person's care.
        Kind.Visibility = m.Remote ? Visibility.Collapsed : Visibility.Visible;
        SteadyCount.Margin = new Thickness(0, 0, m.Remote ? 0 : 12, 0);
        Kind.SelectedIndex = random ? 1 : 0;
        (Steady.Value, From.Value, To.Value) = (d.CpuLimit, d.CpuFrom, d.CpuTo);
        Rests.IsChecked = d.Rests;
        Fill(After, [15, 30, 50, 60, 120, 240], d.RestAfter);
        Fill(For, [5, 10, 15, 30, 60], d.RestFor);
        _filling = false;
        Tell();
    }

    private static void Fill(ComboBox box, int[] minutes, int now)
    {
        if (box.SelectedItem is ComboBoxItem { Tag: int n } && n == now) return;
        box.Items.Clear();
        foreach (var m in minutes.Append(now).Distinct().Order()) box.Items.Add(new ComboBoxItem { Content = $"{m} min", Tag = m, IsSelected = m == now });
    }

    private void Tell()
    {
        if (_of is not { } m) return;
        bool random = Kind.SelectedIndex == 1;
        (Steady.Visibility, SteadyCount.Visibility) = random ? (Visibility.Collapsed, Visibility.Collapsed) : (Visibility.Visible, Visibility.Visible);
        RandomPart.Visibility = random ? Visibility.Visible : Visibility.Collapsed;
        RestTimes.Visibility = Rests.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        (SteadyCount.Text, FromCount.Text, ToCount.Text) = ($"{(int)Steady.Value}%", $"{(int)From.Value}%", $"{(int)To.Value}%");
        Hint.Text = random ? "Changes slowly by itself between these two." + (m.State == MiningState.Mining ? $" Now {m.LimitNow}%." : "")
            : Steady.Value >= 100 ? "Every thread works all the time." : "Every thread takes very short breaks. Less heat, and as much less speed.";
    }

    private void KindChosen(object sender, SelectionChangedEventArgs e)
    {
        if (_filling || _of is not { } m) return;
        if (Kind.SelectedIndex == 1) m.SetCpuRandom((int)From.Value, (int)To.Value); else m.SetCpu((int)Steady.Value);
        Tell();
    }

    private void SteadyMoved(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_filling || _of is not { } m) return;
        m.SetCpu((int)Steady.Value);
        Tell();
    }

    private void RandomMoved(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_filling || _of is not { } m) return;
        // One pushes the other along.
        _filling = true;
        if (From.Value > To.Value) { if (sender == From) To.Value = From.Value; else From.Value = To.Value; }
        _filling = false;
        m.SetCpuRandom((int)From.Value, (int)To.Value);
        Tell();
    }

    private void RestChosen(object sender, SelectionChangedEventArgs e) { if (!_filling) SaveRests(); }

    private void SaveRests()
    {
        if (_filling || _of is not { } m || After.SelectedItem is not ComboBoxItem { Tag: int after } || For.SelectedItem is not ComboBoxItem { Tag: int rest }) return;
        m.SetRests(Rests.IsChecked == true, after, rest);
        Tell();
    }
}
