using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Nitrous.Diagnostics;
using Nitrous.Enums;
using Nitrous.Helpers;
using Nitrous.Localization;
using Nitrous.Managers;
using Nitrous.Ui.Charts;
using Nitrous.Ui.Theme;

using Brush = System.Windows.Media.Brush;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using Brushes = System.Windows.Media.Brushes;
using Size = System.Windows.Size;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;
using ComboBox = System.Windows.Controls.ComboBox;
using CheckBox = System.Windows.Controls.CheckBox;
using MessageBox = System.Windows.MessageBox;
using UserControl = System.Windows.Controls.UserControl;

namespace Nitrous.Ui.Desktop.Pages;

/// <summary>The SILICON page: processor and graphics, split into one scrolling column each.</summary>
public sealed partial class SiliconPage : UserControl
{
    private readonly CpuPowerLimitsSection _cpuLimits;

    public SiliconPage()
    {
        InitializeComponent();

        GpuPowerSmoothPlot.HoverFrameTick += (_, _) => RefreshGpuPowerHover(forceText: false);
        CpuClockSmoothPlot.HoverFrameTick += (_, _) => RefreshCpuClockHover(forceText: false);

        _cpuLimits = new CpuPowerLimitsSection(Dispatcher, new CpuPowerLimitsSection.Controls(
            CpuPowerLimitsCard,
            CpuPowerCapTitle,
            CpuPowerCapSlider,
            CpuPowerCapValueText,
            CpuPowerCapFloorText,
            CpuPowerCapCeilingText,
            CpuPowerCapBurstRow,
            CpuPowerCapBurstTitle,
            CpuPowerCapBurstSlider,
            CpuPowerCapBurstValueText,
            CpuPowerCapBurstFloorText,
            CpuPowerCapBurstCeilingText,
            CpuPowerCapTdcRow,
            CpuPowerCapTdcSlider,
            CpuPowerCapTdcValueText,
            CpuPowerCapTdcFloorText,
            CpuPowerCapTdcCeilingText,
            CpuPowerLimitsText,
            CpuPowerCapStatus,
            CpuPowerCapStatusBox,
            CpuPowerLimitsCaption,
            CpuPowerCapApplyButton,
            CpuPowerCapResetButton), showWhenUnsupported: true);

        Scroller.VerticalScrollBarVisibility = SettingsProfile.Get("ShowScrollbars", 1) == 1
            ? ScrollBarVisibility.Auto
            : ScrollBarVisibility.Hidden;

        // Load NPU metrics asynchronously so the page is not blocked.
        Dispatcher.BeginInvoke(new Action(() => _ = RunNpuUiAsync(null)), DispatcherPriority.Background);
    }

    private DashboardViewModel? Vm => DataContext as DashboardViewModel;

    internal void SetScrollbars(ScrollBarVisibility mode) => Scroller.VerticalScrollBarVisibility = mode;

    internal void RefreshCpuLimits(PowerProfile mode) => _cpuLimits.Refresh(mode);
    internal void RefreshCpuLimitsForce(PowerProfile mode) => _cpuLimits.Refresh(mode);

    /// <summary>The limits card is greyed or shown by the master toggle; re-read it when it moves.</summary>
    private void ManageCpuPower_Changed(object sender, RoutedEventArgs e)
    {
        if (Vm is null || _cpuLimits is null) return;
        _cpuLimits.Refresh(Vm.ActivePowerProfile, force: true);
    }

    /// <summary>
    /// Reads the BIOS MUX state and, only on a machine whose mask can list Automatic, asks whether
    /// Advanced Optimus is driving the display. Neither read writes anything; the apply path below
    /// is the same one the compact page uses.
    /// </summary>
    private void RefreshGpuMux()
    {
        _ = Task.Run(async () =>
        {
            GpuMuxState? state = null;
            bool? dds = null;

            try
            {
                state = await GpuMux.ReadAsync();

                // Only a mask that lists Automatic can be an Advanced Optimus machine. A mask of
                // Hybrid + Discrete is a BIOS MUX by definition, so it is shown without loading
                // nvcpl.dll at all.
                if (state is { Supported: true, Automatic: true })
                    dds = NvidiaDds.IsSupported();
            }
            catch (Exception ex)
            {
                Logger.Warn("GPU MUX: the state could not be read.", ex);
            }

            try
            {
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (Vm is { } vm) vm.LoadGpuMux(state, dds);
                });
            }
            catch (InvalidOperationException)
            {
            }
        });
    }

    /// <summary>
    /// The offset boxes are editable; committing reformats them, so a typed value reads back with
    /// the same shape as the slider and an invalid entry cannot linger.
    /// </summary>
    private void GpuOffsetInput_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.TextBox box) return;

        box.GetBindingExpression(System.Windows.Controls.TextBox.TextProperty)?.UpdateSource();
        if (Vm is not { } vm) return;

        box.Text = box switch
        {
            _ when ReferenceEquals(box, GpuMemoryInput) => vm.GpuMemoryOffsetText,
            _ when ReferenceEquals(box, GpuClockInput) => vm.GpuClockLimitText,
            _ => vm.GpuCoreOffsetText,
        };
    }

    private async void GpuMuxApply_Click(object sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || !vm.GpuMuxCanApply) return;

        var mode = vm.SelectedGpuMux;
        var answer = MessageBox.Show(
            Loc.F("Switch the GPU mode to {0}?\n\n{1}\n\nThis is stored in the firmware and only takes effect after a restart. Save your work before restarting.",
                Loc.T(GpuMux.Name(mode)), GpuMux.Describe(mode)),
            Loc.T("Nitrous - GPU mode"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);

        if (answer != MessageBoxResult.Yes) return;

        vm.GpuMuxBusy = true;
        var result = await GpuMux.ApplyAsync(mode);
        vm.ShowGpuMuxResult(result);
    }

    private void GpuMuxRestart_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(
            Loc.T("Restart now to apply the stored GPU mode?\n\nSave your work first."),
            Loc.T("Nitrous - Restart"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);

        if (answer != MessageBoxResult.Yes) return;

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "shutdown", "/r /t 5 /c \"Nitrous: applying the GPU mode\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }
        catch (Exception ex)
        {
            Logger.Warn("GPU MUX: the restart could not be started.", ex);
        }
    }

    // --- GPU power chart ----------------------------------------------------------------------

    private double _gpuHoverX = double.NaN;

    private void GpuPowerPlot_SizeChanged(object sender, SizeChangedEventArgs e) =>
        Vm?.SetGpuPowerChartSize(e.NewSize.Width, e.NewSize.Height);

    private void GpuPowerPlot_MouseMove(object sender, MouseEventArgs e)
    {
        _gpuHoverX = e.GetPosition(GpuPowerPlot).X;
        GpuPowerSmoothPlot.IsHoverActive = true;
        RefreshGpuPowerHover(forceText: true);
    }

    private void RefreshGpuPowerHover(bool forceText)
    {
        if (Vm is null || double.IsNaN(_gpuHoverX) ||
            !GpuPowerSmoothPlot.TryEvaluateHover(_gpuHoverX, forceText, out var eval) ||
            !eval.Primary.HasValue)
        {
            GpuPowerHoverLine.Visibility = Visibility.Collapsed;
            GpuPowerHoverChip.Visibility = Visibility.Collapsed;
            GpuPowerHoverDot.Visibility = Visibility.Collapsed;
            return;
        }

        GpuPowerHoverLine.X1 = eval.ColumnX;
        GpuPowerHoverLine.X2 = eval.ColumnX;
        GpuPowerHoverLine.Visibility = Visibility.Visible;

        Canvas.SetLeft(GpuPowerHoverDot, eval.ColumnX - 3.5);
        Canvas.SetTop(GpuPowerHoverDot, eval.Primary.ScreenY - 3.0);
        GpuPowerHoverDot.Visibility = Visibility.Visible;

        if (!eval.RefreshText && GpuPowerHoverChip.Visibility == Visibility.Visible)
            return;

        var seconds = Math.Max(0, (int)Math.Round(eval.AgeSeconds));
        var when = seconds < 60
            ? Loc.F("-{0} s", seconds)
            : Loc.F("-{0}:{1:00}", seconds / 60, seconds % 60);
        GpuPowerHoverText.Text = Loc.F("{0} \u00b7 {1:0.0} W", when, eval.Primary.Value);

        GpuPowerHoverChip.Visibility = Visibility.Visible;
        GpuPowerHoverChip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = GpuPowerHoverChip.DesiredSize;
        var width = GpuPowerPlot.ActualWidth > 0 ? GpuPowerPlot.ActualWidth : 620;
        var left = eval.ColumnX < width / 2 ? width - size.Width - 2 : 2;

        Canvas.SetLeft(GpuPowerHoverChip, Math.Max(0, left));
        Canvas.SetTop(GpuPowerHoverChip, 0);
    }

    private void GpuPowerPlot_MouseLeave(object sender, MouseEventArgs e) => ClearGpuPowerHover();

    private void ClearGpuPowerHover()
    {
        _gpuHoverX = double.NaN;
        GpuPowerSmoothPlot.IsHoverActive = false;
        GpuPowerSmoothPlot.ResetHoverThrottle();
        GpuPowerHoverLine.Visibility = Visibility.Collapsed;
        GpuPowerHoverChip.Visibility = Visibility.Collapsed;
        GpuPowerHoverDot.Visibility = Visibility.Collapsed;
    }

    // --- processor clock chart ----------------------------------------------------------------

    private double _cpuHoverX = double.NaN;

    private void CpuClockPlot_SizeChanged(object sender, SizeChangedEventArgs e) =>
        Vm?.SetCpuChartSize(e.NewSize.Width, e.NewSize.Height);

    private void CpuClockPlot_MouseMove(object sender, MouseEventArgs e)
    {
        _cpuHoverX = e.GetPosition(CpuClockPlot).X;
        CpuClockSmoothPlot.IsHoverActive = true;
        RefreshCpuClockHover(forceText: true);
    }

    private void RefreshCpuClockHover(bool forceText)
    {
        if (Vm is not { } vm || double.IsNaN(_cpuHoverX) ||
            !CpuClockSmoothPlot.TryEvaluateHover(_cpuHoverX, forceText, out var eval))
        {
            CpuClockHoverLine.Visibility = Visibility.Collapsed;
            CpuClockHoverChip.Visibility = Visibility.Collapsed;
            CpuClockHoverDot.Visibility = Visibility.Collapsed;
            CpuPowerHoverDot.Visibility = Visibility.Collapsed;
            return;
        }

        CpuClockHoverLine.X1 = eval.ColumnX;
        CpuClockHoverLine.X2 = eval.ColumnX;
        CpuClockHoverLine.Visibility = Visibility.Visible;

        if (eval.Primary.HasValue)
        {
            Canvas.SetLeft(CpuClockHoverDot, eval.ColumnX - 3.5);
            Canvas.SetTop(CpuClockHoverDot, eval.Primary.ScreenY - 3.0);
        }
        CpuClockHoverDot.Visibility = eval.Primary.HasValue ? Visibility.Visible : Visibility.Collapsed;

        if (eval.Secondary.HasValue)
        {
            Canvas.SetLeft(CpuPowerHoverDot, eval.ColumnX - 3.5);
            Canvas.SetTop(CpuPowerHoverDot, eval.Secondary.ScreenY - 3.0);
        }
        CpuPowerHoverDot.Visibility = eval.Secondary.HasValue ? Visibility.Visible : Visibility.Collapsed;

        if (!eval.RefreshText && CpuClockHoverChip.Visibility == Visibility.Visible)
            return;

        var seconds = Math.Max(0, (int)Math.Round(eval.AgeSeconds));
        var when = seconds < 60
            ? Loc.F("-{0} s", seconds)
            : Loc.F("-{0}:{1:00}", seconds / 60, seconds % 60);

        var nearest = FindNearestCpuSample(vm.CpuClockSamples, eval.TimeMs);
        var mhz = eval.Primary.HasValue ? eval.Primary.Value : (nearest?.Mhz ?? 0);
        var watts = eval.Secondary.HasValue ? eval.Secondary.Value : (nearest?.Watts ?? 0);

        var text = nearest is { } s
            ? Loc.F("{0} \u00b7 {1:0.00} GHz \u00b7 {2}%", when, mhz / 1000.0, s.Usage)
            : Loc.F("{0} \u00b7 {1:0.00} GHz", when, mhz / 1000.0);
        if (watts > 0) text = Loc.F("{0} \u00b7 {1:0.0} W", text, watts);
        if (nearest is { Temp: > 0 } withTemp) text += Loc.F(" \u00b7 {0}", TemperatureDisplay.Short(withTemp.Temp));
        CpuClockHoverText.Text = text;

        CpuClockHoverChip.Visibility = Visibility.Visible;
        CpuClockHoverChip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = CpuClockHoverChip.DesiredSize;
        var width = CpuClockPlot.ActualWidth > 0 ? CpuClockPlot.ActualWidth : 620;
        var left = eval.ColumnX < width / 2 ? width - size.Width - 2 : 2;

        Canvas.SetLeft(CpuClockHoverChip, Math.Max(0, left));
        Canvas.SetTop(CpuClockHoverChip, 0);
    }

    private static DashboardViewModel.CpuClockPoint? FindNearestCpuSample(
        IReadOnlyList<DashboardViewModel.CpuClockPoint> samples, double timeMs)
    {
        if (samples.Count == 0) return null;

        var lo = 0;
        var hi = samples.Count - 1;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (ChartPlotSnapshot.ToChartMs(samples[mid].At) < timeMs) lo = mid + 1;
            else hi = mid;
        }

        if (lo > 0 &&
            Math.Abs(ChartPlotSnapshot.ToChartMs(samples[lo - 1].At) - timeMs) <
            Math.Abs(ChartPlotSnapshot.ToChartMs(samples[lo].At) - timeMs))
            lo--;

        return samples[lo];
    }

    private void CpuClockPlot_MouseLeave(object sender, MouseEventArgs e) => ClearCpuClockHover();

    private void ClearCpuClockHover()
    {
        _cpuHoverX = double.NaN;
        CpuClockSmoothPlot.IsHoverActive = false;
        CpuClockSmoothPlot.ResetHoverThrottle();
        CpuClockHoverLine.Visibility = Visibility.Collapsed;
        CpuClockHoverChip.Visibility = Visibility.Collapsed;
        CpuClockHoverDot.Visibility = Visibility.Collapsed;
        CpuPowerHoverDot.Visibility = Visibility.Collapsed;
    }

    /// <summary>Fills the page's one-shot values: PawnIO state and the live chart size.</summary>
    internal void OnShown()
    {
        // The service key outlives an uninstall, so "installed" proves nothing; the badge reports
        // what the driver actually answers, and on an unsupported package it does not apply at all.
        PawnIoBadge.Visibility = PawnIo.HasSupportedCpu ? Visibility.Visible : Visibility.Collapsed;

        var pawnIo = PawnIo.Answers;
        PawnIoTag.Text = pawnIo ? Loc.T("PAWNIO READY") : Loc.T("PAWNIO OFF");
        PawnIoTag.Foreground = (Brush)FindResource(pawnIo ? "SuccessBrush" : "WarnBrush");

        if (PawnIo.HasAmdCpu)
        {
            DisciplineLimitRule.Text =
                Loc.T("PPT, EDC and TDC are strictly lower-only caps - Nitrous never raises a limit above what the firmware reports.");
        }

        if (Vm is { } vm)
        {
            vm.SetGpuPowerChartSize(GpuPowerPlot.ActualWidth, GpuPowerPlot.ActualHeight);
            vm.SetCpuChartSize(CpuClockPlot.ActualWidth, CpuClockPlot.ActualHeight);
        }

        LoadGpuLimits();
        RefreshGpuMux();

        _cpuLimits.Prepare(Vm?.ActivePowerProfile ?? PowerProfile.Performance);
        _cpuLimits.Refresh(Vm?.ActivePowerProfile ?? PowerProfile.Performance);
    }

    private void CpuPowerCapSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) =>
        _cpuLimits.OnSustainedChanged();

    private void CpuPowerCapBurstSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) =>
        _cpuLimits.OnBurstChanged();

    private void CpuPowerCapTdcSlider_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) =>
        _cpuLimits.OnTdcChanged();

    private async void CpuPowerCapApply_Click(object sender, RoutedEventArgs e) =>
        await _cpuLimits.ApplyAsync();

    private async void CpuPowerCapReset_Click(object sender, RoutedEventArgs e) =>
        await _cpuLimits.ResetAsync();

    // ---- EC RAM / ACTP / NPU (AN16S-61 reverse notes; PawnIO LpcACPIEC + xrt-smi + XPU Observer) ----

    private async void EcRead_Click(object sender, RoutedEventArgs e) => await RunEcUiAsync(() =>
    {
        var profile = AcerEcRam.Profile();
        var actp = AcerEcRam.Actp();
        var pl1 = AcerEcRam.Pl1Watts();
        var pl2 = AcerEcRam.Pl2Watts();
        var fan0 = AcerEcRam.CpuFanRpm();
        var fan1 = AcerEcRam.GpuFanRpm();
        var cpuT = AcerEcRam.CpuTemp();
        var gpuT = AcerEcRam.GpuTemp();
        var ambT = AcerEcRam.AmbientTemp();
        var pl1Flag = AcerEcRam.IsPlausiblePl(pl1) ? "" : " (non plausible)";
        var pl2Flag = AcerEcRam.IsPlausiblePl(pl2) ? "" : " (non plausible)";
        return $"Profile 0x86: 0x{profile:X2} ({AcerEcRam.ProfileName(profile)}) | " +
               $"PL1 raw {AcerEcRam.Pl1Raw() ?? "?"} ({pl1:0.0} W{pl1Flag}) | PL2 raw {AcerEcRam.Pl2Raw() ?? "?"} ({pl2:0.0} W{pl2Flag}) | " +
               $"ACTP 0x6D: 0x{actp:X2} ({AcerEcRam.ActpName(actp)}) | fans {fan0}/{fan1} RPM | " +
               $"CPU {cpuT} C / GPU {gpuT} C / amb {ambT} C";
    });

    private async void Actp180_Click(object sender, RoutedEventArgs e) => await RunActpUiAsync(AcerEcRam.Actp180W);

    private async void ActpStock_Click(object sender, RoutedEventArgs e) => await RunActpUiAsync(AcerEcRam.Actp135W);

    private async Task RunActpUiAsync(byte target)
    {
        await RunEcUiAsync(() =>
        {
            var before = AcerEcRam.Actp();
            if (before is null) return "ACTP read failed; nothing written.";
            if (before is not (AcerEcRam.Actp135W or AcerEcRam.Actp180W or AcerEcRam.Actp230W))
                return $"Refused: ACTP is 0x{before:X2} ({AcerEcRam.ActpName(before)}), expected 0x02, 0x07 or 0x08.";
            if (target != AcerEcRam.Actp135W && before != AcerEcRam.Actp135W && before != target)
                return $"Refused: ACTP is 0x{before:X2} ({AcerEcRam.ActpName(before)}); set stock 0x02 (135 W) first.";
            var attempts = 0;
            AcerEcRam.SetActp(target, out var after, out attempts);
            return $"ACTP 0x6D: 0x{before:X2} -> 0x{after:X2} ({AcerEcRam.ActpName(after)}), {attempts} try(ies)";
        });
    }

    private async void PlPreset_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not string key) return;
        await RunEcUiAsync(() =>
        {
            var preset = AcerEcRam.PowerPresets.FirstOrDefault(p =>
                p.Name.StartsWith(key, StringComparison.OrdinalIgnoreCase));
            if (preset.Name is null) return $"Unknown PL preset '{key}'.";
            return AcerEcRam.SetPowerLimits(preset.Pl1H, preset.Pl1L, preset.Pl2H, preset.Pl2L, out var message)
                ? message
                : "Verify failed: " + message;
        });
    }

    private async void EcProfile_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is not string key) return;
        byte? value = key.ToLowerInvariant() switch
        {
            "eco" => 0x0A,
            "balanced" => 0x0B,
            "performance" => 0x0E,
            "turbo" => 0x05,
            _ => null
        };
        if (value is null) return;
        await RunEcUiAsync(() => AcerEcRam.SetProfile(value.Value, out var message)
            ? message
            : "Verify failed: " + message);
    }

    private async void GpuPowerRead_Click(object sender, RoutedEventArgs e) => await RunGpuPowerUiAsync(() =>
    {
        GpuPowerLimit.Read(out var text);
        return text;
    });

    private async void GpuPower115_Click(object sender, RoutedEventArgs e) => await SetGpuPowerAsync(GpuPowerLimit.StockWatts);

    private async void GpuPower130_Click(object sender, RoutedEventArgs e) => await SetGpuPowerAsync(GpuPowerLimit.ExtendedWatts);

    private async Task SetGpuPowerAsync(int watts) => await RunGpuPowerUiAsync(() =>
    {
        var ok = GpuPowerLimit.Set(watts, out var text);
        return ok ? text + "\nSaved: re-applied at Nitrous startup." : text;
    });

    private async void GpuPowerDefault_Click(object sender, RoutedEventArgs e) => await RunGpuPowerUiAsync(() =>
    {
        GpuPowerLimit.Clear(out var text);
        return text;
    });

    private async Task RunGpuPowerUiAsync(Func<string> work)
    {
        GpuPowerStatusText.Text = "GPU power: running...";
        try
        {
            GpuPowerStatusText.Text = await Task.Run(work);
        }
        catch (Exception ex)
        {
            GpuPowerStatusText.Text = "GPU power error: " + ex.Message;
        }
    }

    private async void NpuRead_Click(object sender, RoutedEventArgs e) => await RunNpuUiAsync(null);

    private async void NpuMode_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is string mode) await RunNpuUiAsync(mode);
    }

    private async void NpuObserver_Click(object sender, RoutedEventArgs e)
    {
        NpuStatusText.Text = "XPU Observer: reading...";
        try
        {
            NpuStatusText.Text = await Task.Run(() => NpuObserver.ReadSummary() ??
                "xpu-observer not found (E:/Documents/xpu-observer/src).");
        }
        catch (Exception ex)
        {
            NpuStatusText.Text = "XPU Observer error: " + ex.Message;
        }
    }

    private async Task RunNpuUiAsync(string? mode)
    {
        try
        {
            var text = await Task.Run(() =>
            {
                if (mode is not null && !NpuControl.SetMode(mode, out var message)) return message;
                var modeText = "NPU power mode: " + (NpuControl.ReadMode() ?? "unavailable");
                // Append key XPU observer metrics when available.
                if (NpuObserver.Available)
                {
                    try
                    {
                        var snap = NpuObserver.ReadSnapshot();
                        if (snap.Error is null)
                        {
                            var npu = snap.Npu;
                            var parts = new List<string>();
                            foreach (var m in npu.Metrics)
                            {
                                if (m.Value != "n/d") parts.Add($"{m.Label}: {m.Value} {m.Unit}".Trim());
                            }
                            if (parts.Count > 0) modeText += "\n" + string.Join("  ", parts);
                        }
                    }
                    catch { /* keep mode text only */ }
                }
                return modeText;
            });
            NpuStatusText.Text = text;
            Logger.Info("NPU: " + text);
        }
        catch (Exception ex)
        {
            NpuStatusText.Text = "NPU error: " + ex.Message;
        }
    }

    private async Task RunEcUiAsync(Func<string> work)
    {
        try
        {
            EcStatusText.Text = await Task.Run(work);
            Logger.Info("EC RAM: " + EcStatusText.Text);
        }
        catch (Exception ex)
        {
            EcStatusText.Text = "EC error: " + ex.Message;
            Logger.Warn("EC RAM: " + ex.Message);
        }
    }

    /// <summary>
    /// Reads the GPU's thermal and clock ranges so the tuning sliders describe a real interval.
    /// This is the same read the compact GPU page does on entry; it runs off the UI thread because
    /// every value comes from the driver.
    /// </summary>
    private void LoadGpuLimits()
    {
        if (Vm is not { } vm) return;

        // The saved values follow the tuning pointer, not the active power mode.
        var mode = NvidiaGpuManager.TuningProfile();

        if (GpuPowerState.IsAsleep)
        {
            ApplyGpuLimits(
                vm,
                null,
                GpuThermalTarget.SavedFor(mode),
                null,
                null,
                GpuClockLimit.SavedFor(mode));
            return;
        }

        _ = Task.Run(() =>
        {
            GpuThermalTarget.Limits? thermal;
            int savedThermal, savedCap;
            int? maximumMhz, currentCapMhz;

            try
            {
                thermal = GpuThermalTarget.Read();
                savedThermal = GpuThermalTarget.SavedFor(mode);
                maximumMhz = GpuClockLimit.MaximumMhz();
                currentCapMhz = GpuClockLimit.CurrentCapMhz();
                savedCap = GpuClockLimit.SavedFor(mode);
            }
            catch (Exception ex)
            {
                Logger.Warn("SILICON: the GPU limit state could not be read.", ex);
                return;
            }

            try
            {
                Dispatcher.InvokeAsync(() => ApplyGpuLimits(vm, thermal, savedThermal, maximumMhz, currentCapMhz, savedCap));
            }
            catch (InvalidOperationException)
            {
                // The window closed between the read and the callback.
            }
        });
    }

    private static void ApplyGpuLimits(
        DashboardViewModel vm,
        GpuThermalTarget.Limits? thermal,
        int savedThermal,
        int? maximumMhz,
        int? currentCapMhz,
        int savedCap)
    {
        if (thermal is { } policy)
        {
            vm.GpuThermalTargetNow = policy.Current;
            vm.GpuThermalMinimum = policy.Min;
            vm.GpuThermalMaximum = policy.Default;
            vm.GpuThermalLimit = savedThermal == 0
                ? policy.Default
                : Math.Clamp(savedThermal, policy.Min, policy.Default);
        }
        else
        {
            // Asleep or no policy: there is no range to describe, so the slider stays blank.
            vm.GpuThermalTargetNow = 0;
            vm.GpuThermalMinimum = 0;
            vm.GpuThermalMaximum = 0;
            vm.GpuThermalLimit = 0;
        }

        vm.GpuClockCapNow = currentCapMhz ?? 0;

        if (maximumMhz is { } ceiling && ceiling > GpuClockLimit.FloorMhz)
        {
            vm.GpuClockMinimum = GpuClockLimit.FloorMhz;
            vm.GpuClockMaximum = ceiling;

            // The maximum now includes the profile's offset, so "no cap" is the top of that range - and
            // clamping a saved cap to the stock ceiling would silently turn no-cap into a 3090 cap.
            vm.GpuClockCap = savedCap > 0 ? Math.Min(savedCap, vm.GpuClockMaximum) : vm.GpuClockMaximum;
        }
        else
        {
            vm.GpuClockMinimum = 0;
            vm.GpuClockMaximum = 0;
            vm.GpuClockCap = 0;
        }
    }
}
