using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Nitrous.Localization;
using Nitrous.Managers;
using Button = System.Windows.Controls.Button;
using UserControl = System.Windows.Controls.UserControl;
using Brush = System.Windows.Media.Brush;

namespace Nitrous.Ui.Desktop.Pages;

/// <summary>The APPS page: start, stop and open the folder of every local AI tool.</summary>
public sealed partial class AppsPage : UserControl
{
    private readonly List<(AppEntry Entry, TextBlock Status, TextBlock Action)> _rows = new();
    private DispatcherTimer? _timer;
    private bool _refreshing;

    public AppsPage()
    {
        InitializeComponent();
        TitleText.Text = Loc.T("APPS");
        SubtitleText.Text = Loc.T("Start and stop the local AI tools.");
        EyebrowText.Text = Loc.T("LOCAL AI");
        RefreshButton.Content = Loc.T("Refresh");
        NoteText.Text = Loc.T("The buttons start each tool as installed on this PC. Stop only touches the processes of that tool.");
        BuildRows();
    }

    private void BuildRows()
    {
        var borderBrush = (Brush)FindResource("LineBrush");
        var accentBrush = (Brush)FindResource("AccentBrush");
        var textBrush = (Brush)FindResource("TextPrimaryBrush");
        var mutedBrush = (Brush)FindResource("TextMutedBrush");
        var dimBrush = (Brush)FindResource("TextDimBrush");

        foreach (var entry in AppLauncher.All)
        {
            var border = new Border
            {
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(0, 8, 0, 8)
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel();
            left.Children.Add(new TextBlock
            {
                Text = entry.Name,
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = textBrush
            });
            left.Children.Add(new TextBlock
            {
                Text = entry.Description,
                FontSize = 9.5,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0),
                Foreground = dimBrush
            });
            var status = new TextBlock
            {
                FontSize = 10,
                Margin = new Thickness(0, 3, 0, 0),
                Foreground = mutedBrush,
                Text = "" // filled by RefreshStatuses, off the UI thread
            };
            left.Children.Add(status);
            Grid.SetColumn(left, 0);
            grid.Children.Add(left);

            var actions = new WrapPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0),
                MaxWidth = 230
            };
            var actionText = new TextBlock
            {
                FontSize = 9.5,
                Foreground = mutedBrush,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 2, 0, 0),
                Width = 220
            };

            Button MakeButton(string text, string styleKey, RoutedEventHandler click)
            {
                var b = new Button
                {
                    Content = text,
                    Style = (Style)FindResource(styleKey),
                    Margin = new Thickness(0, 0, 4, 4),
                    Height = 24,
                    Padding = new Thickness(9, 0, 9, 0)
                };
                b.Click += click;
                return b;
            }

            actions.Children.Add(MakeButton(Loc.T("Launch"), "AccentButton", (_, _) => Run(entry, () => AppLauncher.Launch(entry), actionText)));
            actions.Children.Add(MakeButton(Loc.T("Stop"), "SmallButton", (_, _) => Run(entry, () => AppLauncher.Stop(entry), actionText)));
            actions.Children.Add(MakeButton(Loc.T("Folder"), "SmallButton", (_, _) => Run(entry, () => AppLauncher.OpenFolder(entry) ?? "", actionText)));
            actions.Children.Add(actionText);

            Grid.SetColumn(actions, 1);
            grid.Children.Add(actions);

            border.Child = grid;
            AppList.Children.Add(border);
            _rows.Add((entry, status, actionText));
        }
    }

    private void Run(AppEntry entry, Func<string> action, TextBlock actionText)
    {
        try
        {
            actionText.Text = action();
        }
        catch (Exception ex)
        {
            actionText.Text = "erreur : " + ex.Message;
        }
        RefreshStatuses();
    }

    /// <summary>
    /// Reads every status off the UI thread: one read can run netstat and a WMI query, which must
    /// not freeze the page every 3 seconds.
    /// </summary>
    private void RefreshStatuses()
    {
        if (_refreshing || _rows.Count == 0) return;
        _refreshing = true;
        var targets = new List<(TextBlock Status, AppEntry Entry)>(_rows.Count);
        foreach (var (entry, status, _) in _rows) targets.Add((status, entry));

        _ = Task.Run(() =>
        {
            var results = new List<string>(targets.Count);
            foreach (var (_, entry) in targets)
            {
                try { results.Add(StatusText(entry)); }
                catch { results.Add("?"); }
            }
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    for (var i = 0; i < targets.Count && i < results.Count; i++)
                        targets[i].Status.Text = results[i];
                    _refreshing = false;
                }));
            }
            catch
            {
                _refreshing = false;
            }
        });
    }

    /// <summary>Localised status text; the port status is formatted here so it can be translated.</summary>
    private static string StatusText(AppEntry entry)
    {
        var text = AppLauncher.Status(entry);
        const string online = "en ligne (port ";
        if (text.StartsWith(online, StringComparison.Ordinal) && text.EndsWith(")", StringComparison.Ordinal))
            return Loc.F("online (port {0})", text[online.Length..^1]);
        return Loc.T(text);
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshStatuses();
        ActionText.Text = Loc.T("Status refreshed.");
    }

    internal void OnShown()
    {
        RefreshStatuses();
        if (_timer is null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _timer.Tick += Timer_Tick;
        }
        if (!_timer.IsEnabled) _timer.Start();
    }

    internal void OnHidden()
    {
        if (_timer is { IsEnabled: true }) _timer.Stop();
    }

    private void Timer_Tick(object? sender, EventArgs e) => RefreshStatuses();
}
