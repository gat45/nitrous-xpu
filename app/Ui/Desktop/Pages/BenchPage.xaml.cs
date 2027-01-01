using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Nitrous.Enums;
using Nitrous.Localization;
using Nitrous.Managers;
using Nitrous.Ui.Controls;
using Brush = System.Windows.Media.Brush;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using UserControl = System.Windows.Controls.UserControl;
using Orientation = System.Windows.Controls.Orientation;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace Nitrous.Ui.Desktop.Pages;

/// <summary>Bench page: compares power modes (and fan) with one fixed CPU workload, then exports the raw runs.</summary>
public sealed partial class BenchPage : UserControl
{
    private DashboardViewModel? Vm => DataContext as DashboardViewModel;

    private readonly List<CheckBox> _armBoxes = new();
    private bool _ready;
    private bool _running;
    private bool _isOnline;
    private CancellationTokenSource? _cts;
    private BenchReport? _lastReport;
    private string? _lastFolder;

    public BenchPage()
    {
        InitializeComponent();

        TitleText.Text = Loc.T("Bench");
        SubtitleText.Text = Loc.T("Compare power modes and fan. Measures CPU throughput and temperatures.");
        SetupTitle.Text = Loc.T("SETUP");
        MeasureLabel.Text = Loc.T("Measure (s)");
        SettleLabel.Text = Loc.T("Settle (s)");
        RepeatsLabel.Text = Loc.T("Repeats");
        PowerModesLabel.Text = Loc.T("POWER MODES");
        NoteText.Text = Loc.T("Each run applies the power mode and fan, waits, then runs the same CPU workload. CPU limits follow the tuning saved for each mode. The bench puts your power mode and fan back at the end. It measures CPU speed, memory copy and temperatures. It does not measure model tokens/s.");
        ResultsTitle.Text = Loc.T("RESULTS");
        ColArm.Text = Loc.T("Arm");
        ColSingle.Text = Loc.T("1 core");
        ColMulti.Text = Loc.T("All cores");
        ColMem.Text = Loc.T("Memory GB/s");
        ColTemp.Text = Loc.T("CPU °C");
        ColFan.Text = Loc.T("Fan rpm");
        StartButton.Content = Loc.T("Start");
        StopButton.Content = Loc.T("Stop");
        ExportButton.Content = Loc.T("Open folder");
        FanMaxBox.Content = Loc.T("Also test Fan Max");

        foreach (var seconds in new[] { 5, 10, 20, 30 }) MeasureBox.Items.Add(seconds);
        foreach (var seconds in new[] { 3, 5, 10 }) SettleBox.Items.Add(seconds);
        foreach (var count in new[] { 1, 2, 3 }) RepeatsBox.Items.Add(count);

        MeasureBox.SelectedItem = 10;
        SettleBox.SelectedItem = 5;
        RepeatsBox.SelectedItem = 2;

        _ready = true;
        BuildArmBoxes();
        UpdateEstimate();
    }

    /// <summary>A run keeps going when the page is left; only the visible labels stop updating.</summary>
    internal void OnHidden()
    {
    }

    internal void OnShown()
    {
        _ready = false;
        BuildArmBoxes();
        _ready = true;

        if (!AcerWmiManager.IsHardwareSupported())
        {
            StartButton.IsEnabled = false;
            StatusText.Text = Loc.T("Power mode control is not available on this machine.");
        }
        UpdateEstimate();
    }

    private static bool Online =>
        System.Windows.Forms.SystemInformation.PowerStatus.PowerLineStatus ==
        System.Windows.Forms.PowerLineStatus.Online;

    private void BuildArmBoxes()
    {
        _isOnline = Online;
        _armBoxes.Clear();
        ArmsHost.Children.Clear();

        var profiles = new[] { PowerProfile.Eco, PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo };
        var allowed = AcerWmiManager.AllowedProfileChoices(_isOnline);
        foreach (var profile in profiles)
        {
            if (!allowed.Contains(profile)) continue;
            var box = new CheckBox
            {
                Style = (Style)FindResource("ToggleSwitch"),
                Content = Loc.T(profile.ToString()),
                Margin = new Thickness(0, 0, 0, 6),
                HorizontalAlignment = HorizontalAlignment.Left,
                IsChecked = true,
                Tag = profile
            };
            box.Checked += (_, _) => OnArmChanged();
            box.Unchecked += (_, _) => OnArmChanged();
            _armBoxes.Add(box);
            ArmsHost.Children.Add(box);
        }
    }

    private List<BenchArm> SelectedArms()
    {
        var selected = _armBoxes
            .Where(b => b.IsChecked == true && b.Tag is PowerProfile)
            .Select(b => (PowerProfile)b.Tag)
            .ToList();
        var includeFanMax = FanMaxBox.IsChecked == true;
        var arms = new List<BenchArm>();
        foreach (var profile in selected)
        {
            arms.Add(new BenchArm(profile, FanProfile.Auto));
            if (includeFanMax && !AcerWmiManager.FansLockedForMode(profile))
            {
                var max = new BenchArm(profile, FanProfile.Max);
                if (!arms.Contains(max)) arms.Add(max);
            }
        }
        return arms;
    }

    private void FanMax_Toggled(object sender, RoutedEventArgs e) => OnArmChanged();

    private void Setup_Changed(object sender, SelectionChangedEventArgs e) => UpdateEstimate();

    private void OnArmChanged()
    {
        if (_ready) UpdateEstimate();
    }

    private int SelectedInt(ComboBox box, int fallback) =>
        box.SelectedItem is int v ? v : fallback;

    private void UpdateEstimate()
    {
        if (!_ready) return;
        var arms = SelectedArms();
        var repeats = SelectedInt(RepeatsBox, 2);
        var measure = SelectedInt(MeasureBox, 10);
        var settle = SelectedInt(SettleBox, 5);
        var runs = arms.Count * repeats;
        var seconds = runs * (measure + settle);
        var text = runs == 0
            ? Loc.T("Select at least one power mode.")
            : Loc.F("Estimated: {0} runs, {1} min {2:00} s.", runs, seconds / 60, seconds % 60);
        EstimateText.Text = text;
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        if (Vm is not { } vm)
        {
            StatusText.Text = Loc.T("Dashboard not ready.");
            return;
        }
        if (!AcerWmiManager.IsHardwareSupported())
        {
            StatusText.Text = Loc.T("Power mode control is not available on this machine.");
            return;
        }

        var arms = SelectedArms();
        if (arms.Count == 0)
        {
            StatusText.Text = Loc.T("Select at least one power mode.");
            return;
        }

        var measure = TimeSpan.FromSeconds(SelectedInt(MeasureBox, 10));
        var settle = SelectedInt(SettleBox, 5);
        var repeats = SelectedInt(RepeatsBox, 2);

        var previousMode = vm.ActivePowerProfile;
        var previousFan = Enum.TryParse(SettingsManager.Get("LastFanMode", "Auto"), out FanProfile f)
            ? f
            : FanProfile.Auto;

        _running = true;
        _cts = new CancellationTokenSource();
        StartButton.IsEnabled = false;
        StopButton.IsEnabled = true;
        Progress.Value = 0;
        _lastReport = null;
        _lastFolder = null;
        ExportButton.IsEnabled = false;
        ResultsHost.Children.Clear();
        ResultsHeader.Visibility = Visibility.Collapsed;
        ResultsNote.Text = "";

        try
        {
            var report = await BenchRunner.RunAsync(
                arms,
                repeats,
                measure,
                settle,
                arm => ApplyArmAsync(vm, arm),
                (message, fraction) =>
                {
                    StatusText.Text = message;
                    if (fraction is { } value) Progress.Value = value;
                },
                UpdateManager.CurrentVersion,
                _cts.Token);

            _lastReport = report;
            Render(report);

            try
            {
                var folder = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    "nitrous-bench");
                var (json, csv) = BenchRunner.Export(report, folder);
                _lastFolder = folder;
                ExportButton.IsEnabled = true;
                StatusText.Text = Loc.F("Done. Saved: {0}", json);
                _ = csv;
            }
            catch (Exception ex)
            {
                StatusText.Text = Loc.F("Export failed: {0}", ex.Message);
            }
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = Loc.T("Stopped.");
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.F("Bench failed: {0}", ex.Message);
        }
        finally
        {
            // Put the user's own power mode and fan back, whatever happened.
            try
            {
                vm.SetPowerCommand.Execute(previousMode.ToString());
                for (var i = 0; i < 60 && vm.IsPowerModeSwitching; i++) await Task.Delay(100);
                if (!AcerWmiManager.FansLockedForMode(previousMode))
                    vm.SetFanCommand.Execute(previousFan.ToString());
            }
            catch
            {
                // Restoring is best effort; the dashboard sync tick reasserts the saved settings too.
            }

            _running = false;
            _cts?.Dispose();
            _cts = null;
            StartButton.IsEnabled = true;
            StopButton.IsEnabled = false;
            Progress.Value = 1;
            UpdateEstimate();
            if (_lastReport is null) ExportButton.IsEnabled = _lastFolder is not null;
        }
    }

    private static async Task<bool> ApplyArmAsync(DashboardViewModel vm, BenchArm arm)
    {
        // Same normal path as a click on the dashboard: the switch also applies the profile's fan lock
        // (Eco) and the CPU limits saved for that mode.
        vm.SetPowerCommand.Execute(arm.Profile.ToString());

        for (var i = 0; i < 80; i++)
        {
            await Task.Delay(100);
            if (!vm.IsPowerModeSwitching) break;
        }
        if (vm.ActivePowerProfile != arm.Profile) return false;

        if (!AcerWmiManager.FansLockedForMode(arm.Profile))
        {
            vm.SetFanCommand.Execute(arm.Fan.ToString());
            // SetFanCommand is fire-and-forget; give the firmware write time to land.
            await Task.Delay(800);
        }
        return true;
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (!_running)
        {
            return;
        }
        _cts?.Cancel();
        StatusText.Text = Loc.T("Stopping...");
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_lastFolder is null)
            {
                StatusText.Text = Loc.T("Nothing to export yet.");
                return;
            }
            Process.Start(new ProcessStartInfo(_lastFolder) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.F("Export failed: {0}", ex.Message);
        }
    }

    // --- results -----------------------------------------------------------------------------

    private void Render(BenchReport report)
    {
        ResultsHost.Children.Clear();
        var ok = report.Results.Where(r => r.Applied).ToList();
        if (ok.Count == 0)
        {
            ResultsHeader.Visibility = Visibility.Collapsed;
            ResultsNote.Text = "";
            ResultsHost.Children.Add(new TextBlock
            {
                Text = Loc.T("No run was applied. Check that the power mode switch is available."),
                FontSize = 9,
                Margin = new Thickness(0, 8, 0, 0),
                Foreground = (Brush)FindResource("TextMutedBrush")
            });
            return;
        }

        ResultsHeader.Visibility = Visibility.Visible;
        ResultsNote.Text = Loc.F("{0} runs, {1} repeats, {2:0} s per run", ok.Count, report.Repeats, report.MeasureSeconds);

        // Group per arm; average each metric over its repeats and show the best multi-core score first.
        var groups = ok
            .GroupBy(r => r.Arm)
            .Select(g => new
            {
                Arm = g.Key,
                PowerMode = g.First().PowerMode,
                Fan = g.First().Fan,
                Single = g.Average(r => r.SingleMops),
                Multi = g.Average(r => r.MultiMops),
                Mem = g.Average(r => r.MemoryGBps),
                Temp = g.Average(r => r.CpuTempAvgC),
                TempMax = g.Max(r => r.CpuTempMaxC),
                FanRpm = g.Average(r => r.CpuFanAvgRpm),
                Runs = g.Count()
            })
            .OrderByDescending(g => g.Multi)
            .ToList();

        var baseline = groups.Count > 0 ? groups[0].Multi : 0;
        var scores = groups.Select(g => g.Multi).Where(v => v > 0).ToList();
        var worst = scores.Count > 0 ? scores.Min() : 0;

        var colors = new[] { "AccentBrush", "SuccessBrush", "CyanBrush", "WarnBrush" };
        var index = 0;
        foreach (var g in groups)
        {
            ResultsHost.Children.Add(BuildRow(g.Arm, g.PowerMode, g.Fan, g.Single, g.Multi, g.Mem, g.Temp, g.TempMax, g.FanRpm, g.Runs, baseline, worst, colors[index % colors.Length]));
            index++;
        }

        var best = groups[0];
        var gain = baseline > 0 && worst > 0 ? (baseline / worst - 1) * 100 : 0;
        ResultsHost.Children.Add(new TextBlock
        {
            Text = Loc.F("Best all-core score: {0} ({1:0.0} Mops). Gain over the slowest arm: {2:0.0} %.",
                best.Arm, best.Multi, gain),
            FontSize = 8.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
            Foreground = (Brush)FindResource("TextMutedBrush")
        });
    }

    private FrameworkElement BuildRow(
        string arm, string powerMode, string fan,
        double single, double multi, double mem, double tempAvg, int tempMax, double fanRpm, int runs,
        double best, double worst, string accentKey)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        for (var i = 0; i < 5; i++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var name = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        name.Children.Add(new Border
        {
            Width = 3,
            Height = 14,
            Margin = new Thickness(0, 0, 6, 0),
            Background = (Brush)FindResource(accentKey)
        });
        var label = new StackPanel();
        label.Children.Add(new TextBlock
        {
            Text = Loc.F("{0} · {1}", Loc.T(powerMode), fan == "Max" ? Loc.T("Fan Max") : Loc.T("Fan Auto")),
            FontSize = 9.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("TextPrimaryBrush")
        });
        label.Children.Add(new TextBlock
        {
            Text = Loc.F("{0} run(s)", runs),
            FontSize = 7.5,
            Foreground = (Brush)FindResource("TextDimBrush")
        });
        name.Children.Add(label);
        Grid.SetColumn(name, 0);
        grid.Children.Add(name);

        AddCell(grid, 1, single.ToString("0.00", CultureInfo.InvariantCulture), "AccentBrush");
        AddCell(grid, 2, multi.ToString("0.00", CultureInfo.InvariantCulture), "SuccessBrush");
        AddCell(grid, 3, mem.ToString("0.0", CultureInfo.InvariantCulture), "CyanBrush");
        AddCell(grid, 4, tempAvg > 0 ? $"{tempAvg:0} / {tempMax} °C" : "n/d", "WarnBrush");
        AddCell(grid, 5, fanRpm > 0 ? $"{fanRpm:0}" : "n/d", "TextMutedBrush");

        panel.Children.Add(grid);

        var track = new Border
        {
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            Margin = new Thickness(0, 3, 0, 0),
            Background = (Brush)FindResource("TrackBrush")
        };
        var bar = new Border
        {
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = (Brush)FindResource(accentKey),
            Width = SafeWidth(multi, worst, 200)
        };
        var barHost = new Grid();
        barHost.Children.Add(track);
        barHost.Children.Add(bar);
        panel.Children.Add(barHost);

        return panel;
    }

    private static double SafeWidth(double value, double floor, double max)
    {
        if (value <= 0 || floor <= 0) return 0;
        var ratio = value / (floor * 1.15);
        return Math.Max(2, Math.Min(1, ratio) * max);
    }

    private void AddCell(Grid grid, int column, string text, string brushKey)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = 9.5,
            FontFamily = (System.Windows.Media.FontFamily)FindResource("NumFontFamily"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource(brushKey)
        };
        Grid.SetColumn(block, column);
        grid.Children.Add(block);
    }
}
