using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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

    public XpuPage()
    {
        InitializeComponent();
        TitleText.Text = Loc.T("XPU");
        EyebrowText.Text = Loc.T("TELEMETRY");
        SubtitleText.Text = Loc.T("NPU, 880M, GPU and CPU in one place.");
        RefreshButton.Content = Loc.T("Refresh");
        StatusText.Text = Loc.T("Live read from xpu-observer. Refresh every 5 s.");
    }

    internal void OnShown()
    {
        _visible = true;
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
                return;
            }

            CardsHost.Children.Clear();
            CardsHost.Children.Add(BuildCard(snapshot.Npu));
            CardsHost.Children.Add(BuildCard(snapshot.Dgpu));
            CardsHost.Children.Add(BuildCard(snapshot.Igpu));
            CardsHost.Children.Add(BuildCard(snapshot.Cpu));
            CardsHost.Children.Add(BuildCard(snapshot.Processes));
            CardsHost.Children.Add(BuildCard(snapshot.Reference));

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

    private FrameworkElement BuildCard(XpuDevice device)
    {
        var card = new ChamferedBorder
        {
            Style = (Style)FindResource("DashPanel"),
            Margin = new Thickness(0, 0, 0, 10)
        };

        var body = new StackPanel();

        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(new Border
        {
            Width = 3,
            Height = 14,
            Margin = new Thickness(0, 0, 8, 0),
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
            Background = (Brush)FindResource("AccentBrush")
        });
        header.Children.Add(new TrackedTextBlock
        {
            Style = (Style)FindResource("CardTitle"),
            Text = Loc.T(device.Title).ToUpperInvariant()
        });
        if (!string.IsNullOrWhiteSpace(device.Subtitle))
        {
            header.Children.Add(new TextBlock
            {
                Text = device.Subtitle,
                FontSize = 10.5,
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = System.Windows.VerticalAlignment.Center,
                Foreground = (Brush)FindResource("TextMutedBrush")
            });
        }
        body.Children.Add(header);

        if (device.Metrics.Count == 0 && device.Details.Count == 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = "n/d",
                FontSize = 10,
                Margin = new Thickness(0, 10, 0, 0),
                Foreground = (Brush)FindResource("TextMutedBrush")
            });
            card.Child = body;
            return card;
        }

        var lines = new List<string>();
        foreach (var detail in device.Details)
            if (!string.IsNullOrWhiteSpace(detail)) lines.Add(Loc.T(detail));

        if (device.Metrics.Count > 0)
        {
            var tiles = new UniformGrid
            {
                Columns = ColumnsFor(device.Metrics.Count),
                Margin = new Thickness(0, 12, 0, 0)
            };
            foreach (var metric in device.Metrics)
                tiles.Children.Add(BuildTile(metric));
            body.Children.Add(tiles);
        }

        if (lines.Count > 0)
        {
            var footer = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            footer.Children.Add(new Border
            {
                Height = 1,
                Margin = new Thickness(0, 0, TileGap, 8),
                Background = (Brush)FindResource("LineBrush")
            });
            foreach (var line in lines)
            {
                footer.Children.Add(new TextBlock
                {
                    Text = line,
                    FontSize = 10,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 16,
                    Margin = new Thickness(0, 0, 0, 3),
                    Foreground = (Brush)FindResource("TextMutedBrush")
                });
            }
            body.Children.Add(footer);
        }

        card.Child = body;
        return card;
    }

    // Fill the card width evenly: 1 to 4 metrics take one row, 6 take two rows of 3, 12 three rows of 4.
    private static int ColumnsFor(int count)
    {
        if (count <= 4) return count;
        if (count % 4 == 0 || count % 3 != 0) return 4;
        return 3;
    }

    private FrameworkElement BuildTile(XpuMetric metric)
    {
        var primary = (Brush)FindResource("TextPrimaryBrush");
        var dim = (Brush)FindResource("TextDimBrush");
        var muted = (Brush)FindResource("TextMutedBrush");
        var missing = string.IsNullOrEmpty(metric.Value) || metric.Value == "n/d";

        var stack = new StackPanel();

        stack.Children.Add(new TextBlock
        {
            Text = Loc.T(metric.Label).ToUpperInvariant(),
            FontSize = 8.5,
            FontWeight = FontWeights.Bold,
            Foreground = dim
        });

        var valueRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 4, 0, 0)
        };
        valueRow.Children.Add(new TextBlock
        {
            Text = missing ? "n/d" : metric.Value,
            FontSize = missing ? 16 : 22,
            FontWeight = FontWeights.SemiBold,
            Foreground = missing ? muted : primary
        });
        if (!missing && !string.IsNullOrWhiteSpace(metric.Unit))
        {
            valueRow.Children.Add(new TextBlock
            {
                Text = metric.Unit,
                FontSize = 10,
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
            var track = new Grid
            {
                Height = 4,
                Margin = new Thickness(0, 8, 0, 0),
                Background = (Brush)FindResource("LineBrush")
            };
            if (clamped > 0.005)
            {
                track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(clamped, GridUnitType.Star) });
                track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - clamped, GridUnitType.Star) });
                var fill = new Border { Background = barBrush };
                Grid.SetColumn(fill, 0);
                track.Children.Add(fill);
            }
            stack.Children.Add(track);
        }

        return new Border
        {
            Margin = new Thickness(0, 0, TileGap, TileGap),
            Padding = new Thickness(12, 10, 12, 10),
            Background = (Brush)FindResource("WellBrush"),
            BorderBrush = (Brush)FindResource("LineBrush"),
            BorderThickness = new Thickness(1),
            Child = stack
        };
    }
}
