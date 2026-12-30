using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using OiGame.Monitoring;
using Windows.Foundation;

namespace OiGame.App;

public sealed partial class MonitoringView : UserControl
{
    private const int AxisIntervals = 4;
    private readonly TextBlock[] _ticks = new TextBlock[AxisIntervals + 1];
    private readonly MonitoringHistory _history;
    private readonly List<(ToggleButton Button, TextBlock Value)> _cards = [];
    private readonly Dictionary<(string Id, string Name), SensorGroup> _groups = [];
    private readonly SensorIndex _index = new();
    private readonly DispatcherTimer _filterDelay = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private MonitoringSnapshot? _snapshot;
    private bool _preview;
    private HardwareInventory? _inventory;

    internal MonitoringView(MonitoringHistory history)
    {
        _history = history;
        InitializeComponent();
        for (var i = 0; i <= AxisIntervals; i++)
        {
            if (i > 0) ChartAxis.RowDefinitions.Add(new());
            ChartAxis.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var tick = _ticks[i] = Caption("");
            tick.HorizontalAlignment = HorizontalAlignment.Right;
            Grid.SetRow(tick, 2 * i);
            ChartAxis.Children.Add(tick);
        }
        foreach (var metric in history.Metrics)
        {
            var value = new TextBlock { FontSize = 24 };
            var content = new StackPanel { Spacing = 4 };
            content.Children.Add(App.CardTitle(metric.Title));
            content.Children.Add(value);
            var button = new ToggleButton
            {
                Style = (Style)MetricGrid.Resources["MetricButtonStyle"],
                Content = content
            };
            var index = _cards.Count;
            button.Click += (_, _) => SelectMetric(index);
            ToolTipService.SetToolTip(button, $"查看{metric.Title}曲线");
            _cards.Add((button, value));
            MetricGrid.Children.Add(button);
        }
        SelectMetric(history.SelectedIndex);
        Filter.Text = history.Filter;
        _filterDelay.Tick += (_, _) =>
        {
            _filterDelay.Stop();
            UpdateSensorRows();
        };
        Unloaded += (_, _) => PauseFilter();
        Filter.TextChanged += (_, _) =>
        {
            history.Filter = Filter.Text;
            _filterDelay.Stop();
            if (IsLoaded) _filterDelay.Start();
        };
    }

    internal void PauseFilter() => _filterDelay.Stop();

    internal void OnAnchorRequested(ScrollViewer sender, AnchorRequestedEventArgs args)
    {
        if (!IsLoaded) return;
        // Clearing a filter can insert several screens of rows above the previous match.
        // Keep the search box in place while visible, then let the list choose its own anchor.
        var top = Filter.TransformToVisual(sender).TransformPoint(default).Y;
        if (top < sender.ViewportHeight && top + Filter.ActualHeight > 0)
            args.Anchor = Filter;
    }

    private void OnMetricGridSizeChanged(object sender, SizeChangedEventArgs args) =>
        AdaptiveGrid.Arrange(MetricGrid, args.NewSize.Width, 150, 4);

    private void OnFilterBarSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var stacked = args.NewSize.Width < 410;
        Grid.SetRow(Filter, stacked ? 1 : 0);
        Grid.SetColumn(Filter, stacked ? 0 : 1);
        Grid.SetColumnSpan(Filter, stacked ? 2 : 1);
        Filter.Width = stacked ? double.NaN : 320;
        Filter.HorizontalAlignment = stacked ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
        Filter.Margin = stacked ? new Thickness(0, 9, 0, 0) : new Thickness(0);
    }

    private void SelectMetric(int index)
    {
        _history.SelectedIndex = index;
        for (var i = 0; i < _cards.Count; i++)
        {
            _cards[i].Button.IsChecked = i == index;
            _cards[i].Value.Style = i == index ? (Style)MetricGrid.Resources["SelectedMetricValue"] : null;
        }
        ChartTitle.Text = _history.Metrics[index].Title;
        ChartUnit.Text = _history.Metrics[index].Unit;
        DrawChart();
    }

    internal void UpdateReadings(MonitoringSnapshot? snapshot, bool preview = false)
    {
        _snapshot = snapshot;
        _preview = preview;
        for (var i = 0; i < _cards.Count; i++)
        {
            var metric = _history.Metrics[i];
            var sample = snapshot?.Find(metric.Key);
            var (button, value) = _cards[i];
            var text = MonitoringFormatter.Format(sample);
            if (value.Text != text)
            {
                value.Text = text;
                AutomationProperties.SetName(button, $"{metric.Title} {text}");
            }
            var rawName = sample is { IsDerived: false } ? sample.RawName : null;
            if (ToolTipService.GetToolTip(value) as string != rawName)
                ToolTipService.SetToolTip(value, rawName);
        }
        DrawChart();
        UpdateSensorRows();
        // Only build the hardware details once discovery has finished. Sensor
        // rows can already use the provisional inventory for device icons.
        var inventory = preview ? null : snapshot?.Inventory;
        if (ReferenceEquals(_inventory, inventory)) return;
        _inventory = inventory;
        Inventory.Children.Clear();
        foreach (var device in _inventory?.Devices ?? []) Inventory.Children.Add(HardwareRow(device));
        InventorySection.Visibility = Inventory.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ToggleNetworkSpeedUnit(object sender, RoutedEventArgs args)
    {
        _history.NetworkSpeedInBits = !_history.NetworkSpeedInBits;
        foreach (var group in _groups.Values) group.Refresh();
    }

    private static TextBlock Caption(string text) => new()
    {
        Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap,
        Style = App.SecondaryTextStyle
    };

    private static (string Glyph, string Label) HardwareInfo(HardwareKind kind) => kind switch
    {
        HardwareKind.Computer => ("\uE977", "计算机"),
        HardwareKind.Cpu => ("\uE950", "处理器"),
        HardwareKind.Gpu => ("\uE7F4", "显卡"),
        HardwareKind.Memory => ("\uE964", "内存"),
        HardwareKind.Mainboard => ("\uECA5", "主板"),
        HardwareKind.Disk => ("\uE958", "存储设备"),
        HardwareKind.Monitor => ("\uE7F4", "显示器"),
        HardwareKind.Network => ("\uE774", "网络"),
        _ => ("\uE9D9", "其他设备")
    };

    private static FrameworkElement HardwareRow(DeviceIdentity device)
    {
        var (glyph, label) = HardwareInfo(device.Kind);
        if (device.Properties.Count == 0) return new SettingsRow(glyph, label, device.DisplayName);
        var details = new StackPanel();
        var expander = DeviceExpander(glyph, label, device.DisplayName, details);
        expander.Expanding += (_, _) =>
        {
            if (details.Children.Count != 0) return;
            foreach (var (key, text) in device.Properties)
                AddHardwareProperty(details, key, text);
        };
        return expander;
    }

    private static Expander DeviceExpander(string glyph, string title, string? subtitle, FrameworkElement items)
    {
        var card = SettingsRow.Expandable(glyph, title, subtitle, items);
        card.Padding = new Thickness(0);
        // Otherwise the scroller can follow a sensor row in the next group as this one expands.
        if (card.Header is UIElement header) header.CanBeScrollAnchor = true;
        return card;
    }

    private static void AddHardwareProperty(StackPanel items, string key, string content)
    {
        // The expander already supplies the outer border and secondary background.
        var row = new Grid
        {
            Style = (Style)Application.Current.Resources["SettingsSubItemStyle"],
            BorderThickness = new Thickness(0, items.Children.Count == 0 ? 0 : 1, 0, 0),
            ColumnSpacing = 16
        };
        row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new());
        var name = new TextBlock { Text = key };
        var value = new TextBlock
        {
            Text = content, IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis
        };
        ToolTipService.SetToolTip(value, content);
        name.Margin = new Thickness(36, 0, 0, 0);
        name.VerticalAlignment = VerticalAlignment.Center;
        value.HorizontalAlignment = HorizontalAlignment.Right;
        value.TextAlignment = TextAlignment.Right;
        value.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(value, 1);
        row.Children.Add(name);
        row.Children.Add(value);
        items.Children.Add(row);
    }

    private void UpdateSensorRows()
    {
        // A snapshot arriving between keystrokes must not bypass the debounce.
        var filter = _filterDelay.IsEnabled ? _index.Filter : _history.Filter.Trim();
        var changed = _index.Update(_snapshot?.Sensors ?? [], filter);
        if (changed)
        {
            var keys = _index.Groups.Select(g => g.Key).ToHashSet();
            foreach (var key in _groups.Keys.Where(k => !keys.Contains(k)).ToArray())
            {
                SensorGroups.Children.Remove(_groups[key].Card);
                _groups.Remove(key);
            }
            for (var i = 0; i < _index.Groups.Count; i++)
            {
                var device = _index.Groups[i];
                if (!_groups.TryGetValue(device.Key, out var group))
                {
                    var kind = _snapshot!.Inventory.Devices.FirstOrDefault(d => d.SourceId == device.Key.Id)?.Kind
                        ?? HardwareKind.Other;
                    group = new SensorGroup(this, device.Key.Id, device.Key.Name, HardwareInfo(kind).Glyph);
                    _groups.Add(device.Key, group);
                    SensorGroups.Children.Insert(i, group.Card);
                }
                group.SetMatches(device.Matches, filter);
            }
        }
        else
        {
            foreach (var group in _groups.Values) group.Refresh();
        }
        EmptyState.Visibility = !_preview && _snapshot != null && _index.MatchCount == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private sealed class SensorGroup
    {
        private readonly MonitoringView _view;
        private readonly ItemsRepeater _items;
        private readonly Dictionary<UIElement, SensorRow> _realized = [];
        private int[] _matches = [];
        private string _filter = "";
        private bool _wasExpanded;
        public Expander Card { get; }

        public SensorGroup(MonitoringView view, string id, string name, string glyph)
        {
            _view = view;
            _items = new ItemsRepeater
            {
                Layout = new StackLayout(),
                VerticalCacheLength = 0.5,
                ItemTemplate = (DataTemplate)view.Resources["SensorRowTemplate"]
            };
            _items.ElementPrepared += (_, args) =>
            {
                var grid = (Grid)args.Element;
                var row = (SensorRow)(grid.Tag ??= new SensorRow(grid, view));
                row.Index = args.Index;
                grid.BorderThickness = new Thickness(0, args.Index == 0 ? 0 : 1, 0, 0);
                _realized[grid] = row;
                UpdateRow(row);
            };
            _items.ElementClearing += (_, args) => _realized.Remove(args.Element);
            var hasName = !string.IsNullOrWhiteSpace(name) && name != id;
            Card = DeviceExpander(glyph, hasName ? name : id, hasName ? id : null, _items);
            Card.Expanding += (_, _) => ShowReadings();
            Card.Loaded += OnCardLoaded;
        }

        private void OnCardLoaded(object sender, RoutedEventArgs args)
        {
            Card.Loaded -= OnCardLoaded;
            // The expanding content slides by its full height. A virtualized list can
            // retain that intermediate viewport until the next scroll.
            if (VisualTreeHelper.GetChildrenCount(Card) == 0 ||
                VisualTreeHelper.GetChild(Card, 0) is not FrameworkElement root) return;
            var expand = VisualStateManager.GetVisualStateGroups(root)
                .SelectMany(group => group.States).FirstOrDefault(state => state.Name == "ExpandDown");
            if (expand?.Storyboard != null)
                expand.Storyboard.Completed += (_, _) => _items.InvalidateMeasure();
        }

        public void SetMatches(int[] matches, string filter)
        {
            var hadMatches = _matches.Length != 0;
            // Discovery can append another group without changing any of these rows.
            if (!_matches.AsSpan().SequenceEqual(matches)) _matches = matches;
            var wasOpen = Card.IsExpanded;
            if (filter != _filter || (filter.Length > 0 && !hadMatches && matches.Length != 0))
            {
                if (_filter.Length == 0) _wasExpanded = wasOpen;
                _filter = filter;
                Card.IsExpanded = filter.Length > 0 ? matches.Length != 0 : _wasExpanded;
            }
            Card.Visibility = matches.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            // Newly opened cards have already been populated by Expanding.
            if (wasOpen && Card.IsExpanded) ShowReadings();
        }

        private void ShowReadings()
        {
            if (!ReferenceEquals(_items.ItemsSource, _matches))
                _items.ItemsSource = _matches;
            else UpdateRealizedRows();
        }

        public void Refresh()
        {
            if (_realized.Count != 0 && Card.IsExpanded) UpdateRealizedRows();
        }

        private void UpdateRealizedRows()
        {
            foreach (var row in _realized.Values) UpdateRow(row);
        }

        private void UpdateRow(SensorRow row)
        {
            if (row.Index < _matches.Length && _view._snapshot is { } snapshot)
                row.Update(snapshot.Sensors[_matches[row.Index]], _view._history.NetworkSpeedInBits);
        }
    }

    private sealed class SensorRow(Grid grid, MonitoringView view)
    {
        private readonly TextBlock _name = (TextBlock)grid.FindName("ReadingName");
        private readonly TextBlock _source = (TextBlock)grid.FindName("Source");
        private readonly TextBlock _text = (TextBlock)grid.FindName("ReadingValue");
        private Button? _toggle;
        private SensorSample? _last;
        private string? _formatted;
        private bool _bits;
        public int Index { get; set; }

        public void Update(SensorSample sample, bool bits)
        {
            var old = _last;
            var speed = MonitoringFormatter.IsNetworkSpeed(sample);
            var rebound = old == null || old.DeviceId != sample.DeviceId || old.Metric != sample.Metric ||
                old.DisplayName != sample.DisplayName || old.RawName != sample.RawName || old.IsDerived != sample.IsDerived;
            if (!rebound && old!.Quality == sample.Quality && old.Value == sample.Value &&
                old.Unit == sample.Unit && (!speed || _bits == bits)) return;

            if (rebound)
            {
                _name.Text = sample.DisplayName;
                var raw = sample.IsDerived || sample.RawName == sample.DisplayName ? "" : sample.RawName;
                _source.Text = raw;
                _source.Visibility = raw.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
                _text.Visibility = speed ? Visibility.Collapsed : Visibility.Visible;
                if (speed && _toggle == null)
                {
                    _toggle = new Button
                    {
                        Style = (Style)view.Resources["NetworkSpeedButtonStyle"],
                        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right
                    };
                    _toggle.Click += view.ToggleNetworkSpeedUnit;
                    Grid.SetColumn(_toggle, 1);
                    grid.Children.Add(_toggle);
                }
                if (_toggle != null) _toggle.Visibility = speed ? Visibility.Visible : Visibility.Collapsed;
            }

            var formatted = MonitoringFormatter.Format(sample, bits);
            if (rebound || formatted != _formatted)
            {
                if (speed)
                {
                    _toggle!.Content = formatted;
                    AutomationProperties.SetName(_toggle, $"{sample.DisplayName} {formatted}");
                }
                else _text.Text = formatted;
                _formatted = formatted;
            }
            if (speed && (rebound || old!.Value.HasValue != sample.Value.HasValue))
                _toggle!.IsEnabled = sample.Value.HasValue;
            if (speed && (rebound || _bits != bits))
            {
                var hint = bits ? "切换为字节/秒" : "切换为比特/秒";
                ToolTipService.SetToolTip(_toggle!, hint);
                AutomationProperties.SetHelpText(_toggle!, hint);
            }
            _last = sample;
            _bits = bits;
        }
    }

    private void OnChartSizeChanged(object sender, SizeChangedEventArgs args)
    {
        // The grid stays fixed while readings scroll from right to left.
        var width = args.NewSize.Width;
        var height = args.NewSize.Height;
        var grid = new GeometryGroup();
        var columns = width >= 540 ? 18 : 9;
        for (var i = 1; i < columns; i++)
        {
            var x = width * i / columns;
            grid.Children.Add(new LineGeometry { StartPoint = new(x, 0), EndPoint = new(x, height) });
        }
        const int rows = AxisIntervals * 2;
        for (var i = 1; i < rows; i++)
        {
            var y = height * i / rows;
            grid.Children.Add(new LineGeometry { StartPoint = new(0, y), EndPoint = new(width, y) });
        }
        ChartGridLines.Data = grid;
        DrawChart();
    }

    private void DrawChart()
    {
        var metric = _history.Metrics[_history.SelectedIndex];
        IReadOnlyList<double?> samples = metric.Samples;
        if (_preview && _snapshot?.Find(metric.Key) is { Quality: SampleQuality.Valid, Value: double first })
            samples = new double?[] { first };
        NoData.Visibility = samples.Any(s => s.HasValue) ? Visibility.Collapsed : Visibility.Visible;
        Chart.Children.Clear();
        var width = Chart.ActualWidth;
        var height = Chart.ActualHeight;
        if (width <= 0 || height <= 0) return;
        var upper = Math.Max(100, Math.Ceiling((samples.Max() ?? 0) / 20) * 20);
        var lower = Math.Min(0, Math.Floor((samples.Min() ?? 0) / 20) * 20);
        for (var i = 0; i <= AxisIntervals; i++)
            _ticks[i].Text = $"{upper - (upper - lower) * i / AxisIntervals:0}";

        var step = width / (MonitoringHistory.Capacity - 1);
        var startAtBaseline = samples.Count < MonitoringHistory.Capacity;
        for (var i = 0; i < samples.Count;)
        {
            if (samples[i] == null) { i++; continue; }
            // Close each filled area separately so missing samples remain visible gaps.
            var line = new Polyline { StrokeThickness = 1, StrokeLineJoin = PenLineJoin.Round };
            // The first valid reading can arrive late. Draw its approach without adding a sample.
            if (startAtBaseline && samples[i] != lower)
                line.Points.Add(new Point(width - (samples.Count - i) * step, height));
            startAtBaseline = false;
            while (i < samples.Count && samples[i] is { } value)
            {
                var x = width - (samples.Count - 1 - i) * step;
                var y = height * (upper - value) / (upper - lower);
                line.Points.Add(new Point(x, y));
                i++;
            }
            if (line.Points.Count == 1)
            {
                var dot = new Ellipse { Width = 4, Height = 4 };
                Canvas.SetLeft(dot, line.Points[0].X - 2);
                Canvas.SetTop(dot, line.Points[0].Y - 2);
                Chart.Children.Add(dot);
                continue;
            }
            var area = new Polygon { Opacity = 0.14 };
            area.Points.Add(new Point(line.Points[0].X, height));
            foreach (var point in line.Points) area.Points.Add(point);
            area.Points.Add(new Point(line.Points[^1].X, height));
            Chart.Children.Add(area);
            Chart.Children.Add(line);
        }
    }
}
