using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using Nitrous.Localization;
using Nitrous.Managers;
using Nitrous.Ui.Controls;
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;
using TextBlock = System.Windows.Controls.TextBlock;
using UserControl = System.Windows.Controls.UserControl;

namespace Nitrous.Ui.Desktop.Pages;

/// <summary>The XPU page: NPU, iGPU 880M, dGPU, CPU/RAM and processes, read live from xpu-observer.</summary>
public sealed partial class XpuPage : UserControl
{
    private const double TileGap = 8;

    private DispatcherTimer? _timer;
    private bool _busy;
    private bool _visible;
    private readonly List<string> _history = new();
    private XpuSnapshot? _lastSnapshot;

    public XpuPage()
    {
        InitializeComponent();
        TitleText.Text = Loc.T("XPU");
        EyebrowText.Text = Loc.T("TELEMETRY");
        SubtitleText.Text = Loc.T("NPU, 880M, GPU and CPU in one place.");
        RefreshButton.Content = Loc.T("Refresh");
        NpuModeButton.Content = Loc.T("NPU Mode");
        ConfigureObserverButton.Content = Loc.T("Configure observer");
        UpdateObserverButton.Content = Loc.T("Update observer");
        ExportButton.Content = Loc.T("Export");
        StatusText.Text = Loc.T("Live read from xpu-observer. Refresh every 5 s.");
        LegendText.Text = Loc.T("n/d = value not exposed by the driver or sensor. Hover a tile for a short explanation.");
    }

    internal void OnShown()
    {
        _visible = true;
        if (!NpuObserver.Available)
        {
            BannerBorder.Visibility = Visibility.Visible;
            BannerText.Text = "xpu-observer not found. Click 'Configure observer' to set the path.";
        }
        _ = RefreshAsync();
        // The timer and its handler are created once: a second OnShown after OnHidden must not
        // add a second Tick handler (that would call RefreshAsync twice per tick).
        if (_timer is null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _timer.Tick += (_, _) =>
            {
                if (_visible) _ = RefreshAsync();
            };
        }
        if (!_timer.IsEnabled) _timer.Start();
    }

    internal void OnHidden()
    {
        _visible = false;
        if (_timer is { IsEnabled: true }) _timer.Stop();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _ = RefreshAsync();

    private void ConfigureObserver_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            NpuObserver.EnsureConfigFile();
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(NpuObserver.ConfigFilePath)
            {
                UseShellExecute = true
            });
            StatusText.Text = Loc.T("Opened xpu-observer.json. Set ObserverSource and PythonPath, then refresh.");
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.F("Failed to open config: {0}", ex.Message);
        }
    }

    private void NpuMode_Click(object sender, RoutedEventArgs e)
    {
        if (!NpuControl.Available)
        {
            StatusText.Text = Loc.T("NPU control (xrt-smi) not available.");
            return;
        }
        var menu = new System.Windows.Controls.ContextMenu();
        foreach (var mode in new[] { "default", "powersaver", "balanced", "performance", "turbo" })
        {
            var item = new System.Windows.Controls.MenuItem { Header = Loc.T(mode) };
            item.Click += (_, _) => _ = SetNpuModeAsync(mode);
            menu.Items.Add(item);
        }
        menu.PlacementTarget = sender as UIElement;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private async Task SetNpuModeAsync(string mode)
    {
        StatusText.Text = Loc.T("Setting NPU mode...");
        var ok = NpuControl.SetMode(mode, out var message);
        StatusText.Text = message;
        if (ok) _ = RefreshAsync();
    }

    private void Export_Click(object sender, RoutedEventArgs e) => _ = ExportAsync();

    private async Task ExportAsync()
    {
        if (_lastSnapshot is null)
        {
            StatusText.Text = Loc.T("Nothing to export yet.");
            return;
        }
        try
        {
            var folder = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var path = System.IO.Path.Combine(folder, $"xpu-snapshot-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            await System.IO.File.WriteAllLinesAsync(path, _lastSnapshot.AllLines());
            StatusText.Text = Loc.F("Exported: {0}", path);
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.F("Export failed: {0}", ex.Message);
        }
    }

    private void UpdateObserver_Click(object sender, RoutedEventArgs e) => _ = UpdateObserverAsync();

    private async Task UpdateObserverAsync()
    {
        StatusText.Text = Loc.T("Updating observer...");
        try
        {
            var observerDir = System.IO.Path.GetDirectoryName(NpuObserver.ObserverSourcePath);
            if (string.IsNullOrEmpty(observerDir) || !System.IO.Directory.Exists(observerDir))
            {
                StatusText.Text = Loc.T("Observer source not found. Configure xpu-observer.json.");
                return;
            }
            var psi = new System.Diagnostics.ProcessStartInfo("git",
                $"-C \"{observerDir}\" pull --ff-only")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = System.Diagnostics.Process.Start(psi);
            if (process is null)
            {
                StatusText.Text = Loc.T("Update failed: git not found.");
                return;
            }
            var output = await process.StandardOutput.ReadToEndAsync();
            var error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode == 0)
            {
                StatusText.Text = string.IsNullOrWhiteSpace(output)
                    ? Loc.T("Observer up to date.")
                    : Loc.F("Observer updated: {0}", output.Trim());
            }
            else
            {
                StatusText.Text = Loc.F("Update failed: {0}", error.Trim());
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.F("Update failed: {0}", ex.Message);
        }
    }

    private async Task RefreshAsync()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            if (UpdatedText.Text.Length == 0) StatusText.Text = Loc.T("Reading...");
            var snapshot = await Task.Run(NpuObserver.ReadSnapshot);
            if (snapshot.Error is not null)
            {
                StatusText.Text = snapshot.Error;
                BannerBorder.Visibility = Visibility.Visible;
                BannerText.Text = snapshot.Error;
                return;
            }
            BannerBorder.Visibility = Visibility.Collapsed;

            _lastSnapshot = snapshot;
            CardsHost.Children.Clear();
            // Row 1: NPU + dGPU side by side
            var row1 = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var npuCard = BuildCard(snapshot.Npu, "AccentBrush");
            var dgpuCard = BuildCard(snapshot.Dgpu, "SuccessBrush");
            Grid.SetColumn(npuCard, 0);
            Grid.SetColumn(dgpuCard, 1);
            row1.Children.Add(npuCard);
            row1.Children.Add(dgpuCard);
            CardsHost.Children.Add(row1);
            // Row 2: iGPU + CPU side by side
            var row2 = new Grid { Margin = new Thickness(0, 0, 0, 4) };
            row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var igpuCard = BuildCard(snapshot.Igpu, "CyanBrush");
            var cpuCard = BuildCard(snapshot.Cpu, "WarnBrush");
            Grid.SetColumn(igpuCard, 0);
            Grid.SetColumn(cpuCard, 1);
            row2.Children.Add(igpuCard);
            row2.Children.Add(cpuCard);
            CardsHost.Children.Add(row2);
            CardsHost.Children.Add(BuildCard(snapshot.Processes, "TextMutedBrush"));
            CardsHost.Children.Add(BuildCard(snapshot.Reference, "TextDimBrush", "BENCHMARKS, NOT LIVE"));

            var npuLoad = Find(snapshot.Npu, "Load")?.Value ?? "n/d";
            var dgpuLoad = Find(snapshot.Dgpu, "Load")?.Value ?? "n/d";
            var cpuLoad = Find(snapshot.Cpu, "Load")?.Value ?? "n/d";
            var ram = Find(snapshot.Cpu, "RAM use")?.Value ?? "n/d";
            _history.Insert(0, $"{DateTime.Now:HH:mm:ss}  NPU {npuLoad}%  RTX {dgpuLoad}%  CPU {cpuLoad}%  RAM {ram}%");
            if (_history.Count > 5) _history.RemoveAt(_history.Count - 1);
            CardsHost.Children.Add(BuildHistoryCard());

            UpdatedText.Text = Loc.F("Last read: {0}", DateTime.Now.ToString("HH:mm:ss"));
            StatusText.Text = Loc.T("Live read from xpu-observer. Refresh every 5 s.");
        }
        catch (Exception ex)
        {
            StatusText.Text = "XPU error: " + ex.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>Short strip at the top: the four overall figures a user checks first.</summary>
    private FrameworkElement BuildSummary(XpuSnapshot snapshot)
    {
        var tiles = new UniformGrid { Columns = 4, Margin = new Thickness(0, 6, 0, 0) };
        tiles.Children.Add(BuildTile(Find(snapshot.Npu, "Load") ?? new XpuMetric("Load", "n/d", "%"), "NPU", "AccentBrush"));
        tiles.Children.Add(BuildTile(Find(snapshot.Dgpu, "Load") ?? new XpuMetric("Load", "n/d", "%"), "RTX (dGPU)", "SuccessBrush"));
        tiles.Children.Add(BuildTile(Find(snapshot.Cpu, "Load") ?? new XpuMetric("Load", "n/d", "%"), "CPU", "WarnBrush"));
        tiles.Children.Add(BuildTile(Find(snapshot.Cpu, "RAM use") ?? new XpuMetric("RAM use", "n/d", "%"), "RAM", "CyanBrush"));
        return BuildCardShell("At a glance", Loc.T("The four figures to check first."), "AccentBrush", null, tiles, null);
    }

    private static string LabelColor(string label)
    {
        return label.ToLowerInvariant() switch
        {
            "load" => "AccentBrush",
            "temp" => "WarnBrush",
            "power" => "SuccessBrush",
            "freq" => "CyanBrush",
            "dispatch/s" => "AccentBrush",
            "tps est" => "SuccessBrush",
            "contexts" => "CyanBrush",
            "mem" => "WarnBrush",
            "kernels" => "AccentBrush",
            "submissions" => "SuccessBrush",
            "errors" => "DangerBrush",
            "fail rate" => "DangerBrush",
            "cores" => "CyanBrush",
            "ram" => "WarnBrush",
            "ram use" => "WarnBrush",
            "vram" => "SuccessBrush",
            _ => "AccentBrush"
        };
    }

    private static XpuMetric? Find(XpuDevice device, string label)
    {
        foreach (var metric in device.Metrics)
            if (string.Equals(metric.Label, label, StringComparison.OrdinalIgnoreCase)) return metric;
        return null;
    }

    private FrameworkElement BuildCard(XpuDevice device, string accentKey, string? badge = null)
    {
        if (device.Metrics.Count == 0 && device.Details.Count == 0)
        {
            var empty = new TextBlock
            {
                Text = "n/d",
                FontSize = 10,
                Margin = new Thickness(0, 10, 0, 0),
                Foreground = (Brush)FindResource("TextMutedBrush")
            };
            return BuildCardShell(device.Title, device.Subtitle, accentKey, badge, null, new[] { empty });
        }

        FrameworkElement? content = null;
        if (device.Metrics.Count > 0)
        {
            var tiles = new UniformGrid
            {
                Columns = ColumnsFor(device.Metrics.Count),
                Margin = new Thickness(0, 2, 0, 0)
            };
            foreach (var metric in device.Metrics)
                tiles.Children.Add(BuildTile(metric, null, accentKey));
            content = tiles;
        }

        var footer = new List<FrameworkElement>();
        var anyDetail = false;
        foreach (var detail in device.Details)
        {
            if (string.IsNullOrWhiteSpace(detail)) continue;
            if (!anyDetail)
            {
                footer.Add(new Border
                {
                    Height = 1,
                    Margin = new Thickness(0, 0, TileGap, 1),
                    Background = (Brush)FindResource("LineBrush")
                });
                anyDetail = true;
            }
            footer.Add(BuildDetailLine(Loc.T(detail)));
        }

        return BuildCardShell(device.Title, device.Subtitle, accentKey, badge, content, footer);
    }

    private FrameworkElement BuildCardShell(string title, string subtitle, string accentKey, string? badge,
        FrameworkElement? content, IEnumerable<FrameworkElement>? footer)
    {
        var card = new ChamferedBorder
        {
            Style = (Style)FindResource("DashPanel"),
            Margin = new Thickness(0, 0, 2, 2)
        };

        var body = new StackPanel();

        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new Border
        {
            Width = 3,
            Height = 14,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
            Background = (Brush)FindResource(accentKey)
        });
        titleRow.Children.Add(new TrackedTextBlock
        {
            Style = (Style)FindResource("CardTitle"),
            Text = Loc.T(title).ToUpperInvariant(),
            Foreground = (Brush)FindResource(accentKey)
        });
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            var sub = new TextBlock
            {
                Text = subtitle,
                FontSize = 9.5,
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
                Foreground = (Brush)FindResource("TextMutedBrush")
            };
            titleRow.Children.Add(sub);
        }
        Grid.SetColumn(titleRow, 0);
        header.Children.Add(titleRow);

        if (!string.IsNullOrWhiteSpace(badge))
        {
            var pill = new Border
            {
                Padding = new Thickness(7, 2, 7, 2),
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
                BorderBrush = (Brush)FindResource("LineBrush"),
                BorderThickness = new Thickness(1),
                Background = (Brush)FindResource("WellBrush"),
                Child = new TextBlock
                {
                    Text = badge,
                    FontSize = 8,
                    FontWeight = FontWeights.Bold,
                    Foreground = (Brush)FindResource("TextDimBrush")
                }
            };
            Grid.SetColumn(pill, 1);
            header.Children.Add(pill);
        }
        body.Children.Add(new Border
        {
            Height = 2,
            Margin = new Thickness(0, 0, 0, 8),
            Background = (Brush)FindResource(accentKey)
        });
        body.Children.Add(header);

        if (content is not null) body.Children.Add(content);
        if (footer is not null)
            foreach (var element in footer) body.Children.Add(element);

        card.Child = body;
        return card;
    }

    private FrameworkElement BuildHistoryCard()
    {
        var lines = new List<FrameworkElement>();
        foreach (var entry in _history)
            lines.Add(BuildDetailLine(entry));
        if (lines.Count == 0)
            lines.Add(BuildDetailLine(Loc.T("No reads yet.")));
        return BuildCardShell(Loc.T("Recent reads"), Loc.T("Last 5 refreshes"), "TextDimBrush", null, null, lines);
    }

    private FrameworkElement BuildDetailLine(string detail)
    {
        var block = new TextBlock
        {
            FontSize = 8.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 12,
            Margin = new Thickness(0, 0, TileGap, 1),
            Foreground = (Brush)FindResource("TextMutedBrush")
        };
        var cut = detail.IndexOf(": ", StringComparison.Ordinal);
        if (cut > 0)
        {
            block.Inlines.Add(new Run(detail[..(cut + 1)])
            {
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("TextDimBrush")
            });
            block.Inlines.Add(new Run(detail[(cut + 1)..]));
        }
        else
        {
            block.Inlines.Add(new Run(detail));
        }
        return block;
    }

    // Fill the card width evenly: 1 to 4 metrics take one row, 6 take two rows of 3, 12 three rows of 4.
    private static int ColumnsFor(int count)
    {
        if (count <= 4) return count;
        if (count % 4 == 0 || count % 3 != 0) return 4;
        return 3;
    }

    private FrameworkElement BuildTile(XpuMetric metric, string? labelOverride = null, string? accentKey = null)
    {
        var primary = (Brush)FindResource("TextPrimaryBrush");
        var dim = (Brush)FindResource("TextDimBrush");
        var muted = (Brush)FindResource("TextMutedBrush");
        var missing = string.IsNullOrEmpty(metric.Value) || metric.Value == "n/d";

        var labelColor = metric.ValueBrushKey ?? LabelColor(metric.Label);

        var stack = new StackPanel();

        stack.Children.Add(new TextBlock
        {
            Text = (labelOverride ?? DisplayLabel(metric.Label)).ToUpperInvariant(),
            FontSize = 8,
            FontWeight = FontWeights.Bold,
            Foreground = dim
        });

        var valueRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 0)
        };
        valueRow.Children.Add(new TextBlock
        {
            Text = missing ? "n/d" : metric.Value,
            FontSize = missing ? 10 : 14,
            FontWeight = FontWeights.Bold,
            Foreground = missing ? muted : (accentKey is not null ? (Brush)FindResource(accentKey) : primary)
        });
        if (!missing && !string.IsNullOrWhiteSpace(metric.Unit))
        {
            valueRow.Children.Add(new TextBlock
            {
                Text = metric.Unit,
                FontSize = 8,
                Margin = new Thickness(4, 0, 0, 4),
                VerticalAlignment = System.Windows.VerticalAlignment.Bottom,
                Foreground = muted
            });
        }
        stack.Children.Add(valueRow);

        if (metric.Fraction is { } fraction)
        {
            var clamped = Math.Clamp(fraction, 0, 1);
            var barBrush = clamped >= 0.9
                ? (Brush)FindResource("DangerBrush")
                : clamped >= 0.75
                    ? (Brush)FindResource("WarnBrush")
                    : (Brush)FindResource("AccentBrush");
            if (!string.Equals(metric.Unit, "%", StringComparison.Ordinal))
            {
                stack.Children.Add(new TextBlock
                {
                    Text = clamped.ToString("P0"),
                    FontSize = 9,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                    Margin = new Thickness(0, 2, 0, 0),
                    Foreground = muted
                });
            }
            var gaugeSize = 20.0;
            var gauge = new RadialArcGauge
            {
                Width = gaugeSize,
                Height = gaugeSize,
                Value = clamped * 100,
                TrackBrush = (Brush)FindResource(accentKey ?? "TrackBrush"),
                TickBrush = (Brush)FindResource("Line2Brush"),
                ValueBrush = (Brush)FindResource(labelColor),
                InnerBrush = (Brush)FindResource("LineBrush"),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0)
            };
            stack.Children.Add(gauge);
        }

        var tileAccent = accentKey is not null ? (Brush)FindResource(accentKey) : (Brush)FindResource("LineBrush");
        var tile = new Border
        {
            Margin = new Thickness(0, 0, TileGap, TileGap),
            Padding = new Thickness(14, 12, 14, 12),
            Background = (Brush)FindResource("WellBrush"),
            BorderBrush = tileAccent,
            BorderThickness = new Thickness(1.5),
            CornerRadius = new CornerRadius(8),
            Child = stack
        };
        if (missing) tile.Opacity = 0.7;

        var help = TooltipFor(metric.Label);
        ToolTipService.SetInitialShowDelay(tile, 400);
        ToolTipService.SetShowDuration(tile, 15000);
        ToolTipService.SetToolTip(tile, missing
            ? Loc.T("n/d: this value is not exposed on this device.") + (help.Length > 0 ? "\n" + help : "")
            : help.Length > 0 ? help : DisplayLabel(metric.Label));
        return tile;
    }

    /// <summary>Plain-language name shown on the tile (the observer keeps short technical keys).</summary>
    private static string DisplayLabel(string label) => label switch
    {
        "Temp" => "Temperature",
        "Freq" => "Frequency",
        "Dispatch/s" => "Dispatches/s",
        "TPS est" => "Est. speed",
        "Contexts" => "Contexts",
        "Mem" => "Memory",
        "Fail rate" => "Error rate",
        "Shared mem" => "Shared memory",
        "Dedicated" => "Dedicated memory",
        "RAM use" => "RAM in use",
        "Processes" => "Running",
        _ => label
    };

    /// <summary>One line that says what the number means, shown on hover.</summary>
    private static string TooltipFor(string label)
    {
        var text = label switch
        {
            "Load" => "Share of the time the device is working. 100 % means fully busy.",
            "Temp" => "Current temperature read from the device sensor.",
            "Power" => "Power draw now, in watts.",
            "Freq" => "Current clock frequency.",
            "Dispatch/s" => "Work items the NPU starts per second. It falls to zero when the model is idle.",
            "TPS est" => "Estimated text speed, in tokens per second, from the NPU counters.",
            "Contexts" => "Active NPU work contexts (programs that use the NPU).",
            "Memory" => "Memory reported for the NPU.",
            "Kernels" => "NPU kernels run since the driver started.",
            "Submissions" => "Work batches sent to the NPU since the driver started.",
            "Errors" => "NPU errors counted since the driver started.",
            "Error rate" => "Share of NPU work that failed.",
            "Shared mem" => "Memory shared with the system RAM, as Windows reports it.",
            "Dedicated" => "Memory reserved for the graphics device.",
            "Cores" => "Logical processors seen by Windows.",
            "RAM" => "RAM in use compared with the total RAM.",
            "RAM in use" => "Share of the total RAM in use.",
            "VRAM" => "GPU memory in use compared with the total GPU memory.",
            "Running" => "Processes that use the NPU, the dGPU or the iGPU.",
            "NPU users" => "Processes with an active NPU context.",
            _ => label.Contains("prefill", StringComparison.OrdinalIgnoreCase)
                ? "Benchmark result, in tokens per second: reading a prompt (prefill). Measured once, not live."
                : label.Contains("gen", StringComparison.OrdinalIgnoreCase)
                    ? "Benchmark result, in tokens per second: writing the answer (generation). Measured once, not live."
                    : label.Contains("emb", StringComparison.OrdinalIgnoreCase)
                        ? "Benchmark result, in tokens per second for embeddings. Measured once, not live."
                        : label.StartsWith("NPU", StringComparison.OrdinalIgnoreCase) || label.StartsWith("RTX", StringComparison.OrdinalIgnoreCase) ||
                          label.StartsWith("880M", StringComparison.OrdinalIgnoreCase) || label.StartsWith("CPU", StringComparison.OrdinalIgnoreCase)
                            ? "Benchmark result from our runs, not a live value."
                            : ""
        };
        return Loc.T(text);
    }
}
