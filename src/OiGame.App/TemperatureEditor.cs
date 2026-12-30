using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OiGame.Configuration;

namespace OiGame.App;

internal sealed class TemperatureEditor
{
    internal ComboBox Source { get; } = new()
    {
        HorizontalAlignment = HorizontalAlignment.Right, PlaceholderText = "暂无可用温度"
    };
    internal NumberBox Low { get; } = new()
    {
        Minimum = 0, Maximum = 120, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
    };
    internal NumberBox High { get; } = new()
    {
        Minimum = 1, Maximum = 130, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
    };
    internal SettingsRow[] Rows { get; }
    private readonly string? preferredKey;
    private readonly SettingsRow sourceRow;
    internal bool HasSources { get; private set; }
    internal event Action? SourcesAvailable;
    internal (string? SensorKey, double Minimum, double Maximum) Value =>
        ((Source.SelectedItem as ComboBoxItem)?.Tag as string, Low.Value, High.Value);

    internal TemperatureEditor(TemperatureEffectSettings settings, IEnumerable<(string Key, string Name)> sensors)
    {
        preferredKey = settings.SourceDeviceKey;
        LoadSources(sensors);
        sourceRow = SettingsRow.Field("温度来源", Source, 356);
        Source.DropDownOpened += OnSourceOpened;
        Source.DropDownClosed += OnSourceClosed;
        Low.Value = settings.MinimumCelsius;
        High.Value = settings.MaximumCelsius;
        Rows =
        [
            sourceRow,
            SettingsRow.Field("低温阈值 (°C)", Low, 112),
            SettingsRow.Field("高温阈值 (°C)", High, 112)
        ];
    }

    private void OnSourceOpened(object? sender, object args)
    {
        // WinUI moves the selected label into the popup. Keep the right-aligned box from shrinking.
        Source.Width = Source.ActualWidth;
        var available = sourceRow.ActualWidth - Source.TransformToVisual(sourceRow).TransformPoint(default).X;
        foreach (ComboBoxItem item in Source.Items) item.MaxWidth = available;
    }

    private void OnSourceClosed(object? sender, object args) => Source.ClearValue(FrameworkElement.WidthProperty);

    internal void Detach()
    {
        Source.DropDownOpened -= OnSourceOpened;
        Source.DropDownClosed -= OnSourceClosed;
        SourcesAvailable = null;
    }

    // A lighting page can be open before monitoring produces a temperature.
    // Populate once, without rebuilding the page or turning selection into a user edit.
    internal void LoadSources(IEnumerable<(string Key, string Name)> sensors)
    {
        if (HasSources) return;
        foreach (var (key, name) in sensors)
        {
            var label = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis };
            ToolTipService.SetToolTip(label, name);
            Source.Items.Add(new ComboBoxItem { Content = label, Tag = key });
        }
        Source.SelectedItem = preferredKey == null ? Source.Items.FirstOrDefault()
            : Source.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == preferredKey);
        HasSources = Source.Items.Count > 0;
        Source.IsEnabled = Low.IsEnabled = High.IsEnabled = HasSources;
        if (HasSources) SourcesAvailable?.Invoke();
    }
}
