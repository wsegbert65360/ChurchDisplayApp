using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ChurchDisplayApp.Services;

namespace ChurchDisplayApp;

/// <summary>
/// Lets the operator click the projector on a scaled picture of the Windows display layout.
/// Works for any number of screens, side by side or stacked. The operator's own screen cannot be chosen.
/// </summary>
public partial class MonitorSelectionWindow : Window
{
    /// <summary>The screen the operator clicked, or null when cancelled.</summary>
    public MonitorService.MonitorBounds? SelectedMonitor { get; private set; }

    public MonitorSelectionWindow(
        IReadOnlyList<MonitorService.MonitorBounds> monitors,
        MonitorService.MonitorBounds? operatorMonitor,
        MonitorService.MonitorBounds? currentProjector)
    {
        InitializeComponent();
        BuildLayout(monitors, operatorMonitor, currentProjector);
    }

    private void BuildLayout(
        IReadOnlyList<MonitorService.MonitorBounds> monitors,
        MonitorService.MonitorBounds? operatorMonitor,
        MonitorService.MonitorBounds? currentProjector)
    {
        if (monitors.Count == 0) return;

        var minX = monitors.Min(m => m.Left);
        var minY = monitors.Min(m => m.Top);
        var maxX = monitors.Max(m => m.Right);
        var maxY = monitors.Max(m => m.Bottom);
        const double gap = 6;
        var scale = Math.Min(LayoutCanvas.Width / Math.Max(1, maxX - minX), LayoutCanvas.Height / Math.Max(1, maxY - minY));
        var offsetX = (LayoutCanvas.Width - (maxX - minX) * scale) / 2;
        var offsetY = (LayoutCanvas.Height - (maxY - minY) * scale) / 2;

        var accent = TryFindResource("PrimaryAccentBrush") as Brush ?? Brushes.SteelBlue;
        var tileBackground = TryFindResource("MonitorSelectionBackgroundBrush") as Brush ?? Brushes.AliceBlue;

        // Number screens left-to-right, then top-to-bottom, so the numbers read naturally on the picture.
        var ordered = monitors.OrderBy(m => m.Left).ThenBy(m => m.Top).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var m = ordered[i];
            var isOperator = operatorMonitor != null && DisplaySelection.SameMonitor(m, operatorMonitor);
            var isCurrent = currentProjector != null && DisplaySelection.SameMonitor(m, currentProjector);

            var label = new TextBlock
            {
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 11
            };
            label.Inlines.Add(new System.Windows.Documents.Run($"{i + 1}") { FontSize = 20, FontWeight = FontWeights.Bold });
            label.Inlines.Add(new System.Windows.Documents.LineBreak());
            if (isOperator)
            {
                label.Inlines.Add(new System.Windows.Documents.Run("These controls") { FontWeight = FontWeights.Bold });
                label.Inlines.Add(new System.Windows.Documents.LineBreak());
            }
            else if (!string.IsNullOrEmpty(m.FriendlyName))
            {
                label.Inlines.Add(new System.Windows.Documents.Run(m.FriendlyName) { FontWeight = FontWeights.SemiBold });
                label.Inlines.Add(new System.Windows.Documents.LineBreak());
            }
            label.Inlines.Add(new System.Windows.Documents.Run(DisplaySelection.MonitorDetails(m)));
            if (isCurrent)
            {
                label.Inlines.Add(new System.Windows.Documents.LineBreak());
                label.Inlines.Add(new System.Windows.Documents.Run("(current projector)") { FontStyle = FontStyles.Italic });
            }

            FrameworkElement tile;
            if (isOperator)
            {
                tile = new Border
                {
                    Background = Brushes.Gainsboro,
                    BorderBrush = Brushes.Gray,
                    BorderThickness = new Thickness(1),
                    Child = label,
                    ToolTip = "The control window is on this screen, so it cannot be the projector."
                };
                label.Foreground = Brushes.DimGray;
            }
            else
            {
                var button = new Button
                {
                    Content = label,
                    Background = tileBackground,
                    BorderBrush = accent,
                    BorderThickness = new Thickness(isCurrent ? 3 : 1),
                    Cursor = System.Windows.Input.Cursors.Hand,
                    ToolTip = $"Use screen {i + 1} ({DisplaySelection.RelativePosition(m, operatorMonitor)}) as the projector"
                        + (DisplaySelection.WindowsDisplayNumber(m.DeviceName) is int n ? $"\nWindows device: DISPLAY{n}" : ""),
                    Tag = m
                };
                button.Click += MonitorButton_Click;
                tile = button;
            }

            tile.Width = Math.Max(40, (m.Right - m.Left) * scale - gap);
            tile.Height = Math.Max(40, (m.Bottom - m.Top) * scale - gap);
            Canvas.SetLeft(tile, offsetX + (m.Left - minX) * scale + gap / 2);
            Canvas.SetTop(tile, offsetY + (m.Top - minY) * scale + gap / 2);
            LayoutCanvas.Children.Add(tile);
        }
    }

    private void MonitorButton_Click(object sender, RoutedEventArgs e)
    {
        SelectedMonitor = (sender as Button)?.Tag as MonitorService.MonitorBounds;
        DialogResult = SelectedMonitor != null;
        Close();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        SelectedMonitor = null;
        DialogResult = false;
        Close();
    }
}
