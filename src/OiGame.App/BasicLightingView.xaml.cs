using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using OiGame.Lighting;
using Windows.Foundation;
using Windows.UI;
using ShapePath = Microsoft.UI.Xaml.Shapes.Path;

namespace OiGame.App;

public sealed partial class BasicLightingView : UserControl
{
    private BasicLightingScene scene = null!;
    private TemperatureEditor temperature = null!;
    private LightingDraft Draft => scene.Current;
    private Action<LightingRequest, bool>? changed;
    private long? wheelColorToken;
    private bool syncing, loadingChannel;
    private readonly List<Button> tiles = [];
    private static Visibility Visible(bool show) => show ? Visibility.Visible : Visibility.Collapsed;
    private static SolidColorBrush Paint(byte r, byte g, byte b) => new(Color.FromArgb(255, r, g, b));

    public BasicLightingView() => InitializeComponent();

    internal void Configure(BasicLightingScene model, TemperatureEditor temperature, Action<LightingRequest, bool> schedule)
    {
        scene = model;
        this.temperature = temperature;
        changed = schedule;
        foreach (var row in temperature.Rows) Temperature.AddSubItem(row);
        Temperature.ShowSubItems(true);
        // Restore the tab before listening for edits. A default selected item in
        // XAML can otherwise override a spatial scene when the template loads.
        Modes.SelectedItem = scene.IsSpatial ? SpaceTab : GlobalTab;
        AddSwatches();
        UpdateDevices();
        DisplayMode();
        SizeChanged += (_, e) => Fit(e.NewSize.Width);
        Map.SizeChanged += (_, _) => DrawLayout();
        Modes.SelectionChanged += (_, _) =>
        {
            if (!IsLoaded || Modes.SelectedItem == null || scene.IsSpatial == (Modes.SelectedItem == SpaceTab)) return;
            scene.IsSpatial = Modes.SelectedItem == SpaceTab;
            DisplayMode();
        };
        Brightness.ValueChanged += (_, _) => { if (!syncing) { Draft.Brightness = Brightness.Value / 100; Edit(); } };
        Speed.ValueChanged += (_, _) => { if (!syncing) { Draft.Speed = (int)Speed.Value; Edit(); } };
        Sensitivity.ValueChanged += (_, _) => { if (!syncing) { Draft.Sensitivity = (int)Sensitivity.Value; Edit(); } };
        DirectionSelector.SelectionChanged += (_, _) =>
        {
            var index = DirectionSelector.SelectedIndex;
            if (syncing || index == Draft.Direction) return;
            if (index < 0)
            {
                DirectionSelector.SelectedIndex = Draft.Direction;
                return;
            }
            Draft.Direction = index;
            Edit();
        };
        wheelColorToken = Wheel.RegisterPropertyChangedCallback(ColorSpectrum.ColorProperty, (_, _) => Pick(Wheel.Color));
        Picker.ColorChanged += OnPickerColorChanged;
        temperature.Source.SelectionChanged += OnTemperatureSourceChanged;
        temperature.Low.ValueChanged += OnTemperatureLimitChanged;
        temperature.High.ValueChanged += OnTemperatureLimitChanged;
        TurnOff.Click += (_, _) => Edit(power: true);
        Channel.SelectionChanged += (_, _) => LoadChannel();
        OrientationBox.SelectionChanged += (_, _) => Rearrange();
        Reverse.Click += (_, _) => Rearrange();
        Offset.ValueChanged += (_, _) => Rearrange();
        Undo.Click += (_, _) =>
        {
            if (Channel.SelectedItem is not ComboBoxItem item) return;
            scene.ResetLayout((int)item.Tag);
            LoadChannel();
            DrawLayout();
            Edit();
        };
    }

    internal void Detach()
    {
        changed = null;
        if (wheelColorToken is not { } token) return;
        wheelColorToken = null;
        Wheel.UnregisterPropertyChangedCallback(ColorSpectrum.ColorProperty, token);
        Picker.ColorChanged -= OnPickerColorChanged;
        temperature.Source.SelectionChanged -= OnTemperatureSourceChanged;
        temperature.Low.ValueChanged -= OnTemperatureLimitChanged;
        temperature.High.ValueChanged -= OnTemperatureLimitChanged;
    }

    private void OnPickerColorChanged(ColorPicker sender, ColorChangedEventArgs args) => Pick(args.NewColor);

    private void OnTemperatureSourceChanged(object sender, SelectionChangedEventArgs args)
    {
        if (temperature.HasSources && scene.EditingPreset?.Id == nameof(EasyEffect.StatusDisplay)) Edit();
    }

    private void OnTemperatureLimitChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) => Edit();

    private void Edit(bool power = false, bool choose = false)
    {
        if (changed == null || syncing || !IsLoaded) return;
        if (!power && !choose && scene.EditingPreset == null) return;
        var request = scene.BeginEdit(power);
        if (choose || power) DisplayPreset();
        UpdateValues();
        if (request != null) changed(request, power);
    }

    internal void Complete(LightingRequest request, bool submitted)
    {
        scene.Complete(request, submitted);
        DisplayPreset();
        UpdateValues();
    }

    internal void TemperatureAvailable(LightingRequest? restored)
    {
        if (restored?.UsesTemperature == true && scene.Pending == null && !scene.LightsOff &&
            scene.Selected.IsSubsetOf(restored.DeviceKeys))
            Complete(restored, true);
        else UpdateTileAvailability();
    }

    internal void SelectionChanged()
    {
        UpdateDevices();
        if (scene.ShouldSyncSelection) Edit(choose: true);
        else
        {
            scene.CancelPending();
            DisplayPreset();
            UpdateValues();
        }
    }

    private void UpdateDevices()
    {
        Channel.Items.Clear();
        for (var i = 0; i < scene.Layout.Length; i++)
        {
            var channel = scene.Layout[i];
            if (!channel.Enabled || !scene.Selected.Contains(channel.Device)) continue;
            var device = scene.Devices.First(d => d.Key == channel.Device);
            var label = device.Channels.First(c => c.Index == channel.ChannelIndex).Name;
            Channel.Items.Add(new ComboBoxItem { Content = $"{BasicLightingScene.DeviceName(device)} {label}（{channel.Length} 颗）", Tag = i });
        }
        Adjust.IsEnabled = Channel.Items.Count > 0;
        if (Adjust.IsEnabled) Channel.SelectedIndex = 0;
        LoadChannel();
        if (scene.IsSpatial) DrawLayout();
    }

    private void DisplayMode()
    {
        syncing = true;
        Effects.Children.Clear();
        tiles.Clear();
        foreach (var preset in Draft.Presets)
        {
            var icon = (ShapePath)((DataTemplate)Resources[preset.Icon + "Icon"]).LoadContent();
            var content = new StackPanel { Spacing = 4, Orientation = Orientation.Vertical };
            icon.HorizontalAlignment = HorizontalAlignment.Center;
            content.Children.Add(icon);
            content.Children.Add(new TextBlock { Text = preset.Name, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center });
            var button = new Button
            {
                Template = (ControlTemplate)Resources["EffectTileTemplate"],
                Tag = preset, Content = content, Height = double.NaN, Padding = new Thickness(4, 8, 4, 8),
                CornerRadius = new CornerRadius(6), HorizontalAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(button, preset.Name);
            button.Click += (_, _) => { Draft.Effect = preset; Edit(choose: true); };
            Effects.Children.Add(button);
            tiles.Add(button);
        }
        Brightness.Value = Math.Round(Draft.Brightness * 100);
        Speed.Value = Draft.Speed;
        Sensitivity.Minimum = scene.IsSpatial ? 1 : 0;
        Sensitivity.Maximum = scene.IsSpatial ? 100 : 255;
        Sensitivity.Value = Draft.Sensitivity;
        DisplayPreset();
        Fit(ActualWidth);
        if (scene.IsSpatial) DrawLayout();
        UpdateValues();
        syncing = false;
    }

    private void DisplayPreset()
    {
        var current = scene.EditingPreset;
        if (current != null) Draft.Effect = current;
        var applied = scene.AppliedPreset;
        TurnOff.IsEnabled = scene.Selected.Count > 0 && (!scene.LightsOff || scene.CanResume);
        TurnOff.Content = scene.CanResume ? "恢复灯效" : "关闭选中灯光";
        DisplayColor();
        UpdateTileAvailability();
        foreach (var tile in tiles)
        {
            var selected = ReferenceEquals(tile.Tag, applied);
            tile.Style = (Style)Resources[selected ? "SelectedEffectTile" : "EffectTile"];
            var icon = (ShapePath)((StackPanel)tile.Content).Children[0];
            icon.Style = (Style)Resources[selected ? "SelectedEffectStroke" : "EffectStroke"];
            AutomationProperties.SetItemStatus(tile, selected ? "已选择" : "");
        }
        var status = current?.Id == nameof(EasyEffect.StatusDisplay);
        var chroma = current?.Id == nameof(EasyEffect.RazerConnect);
        var asleep = current?.Id == "Sleep";
        Palette.Visibility = Visible(current?.Color == true);
        Chroma.Visibility = Visible(chroma);
        Temperature.Visibility = Visible(status);
        Preview.Visibility = Visible(scene.IsSpatial);
        Brightness.IsEnabled = current != null && !asleep;
        SpeedRow.Visibility = Visible(current?.Speed == true);
        SensitivityRow.Visibility = Visible(current?.Music == true);
        Direction.Visibility = Visible(current?.Direction == true);
    }

    private void UpdateTileAvailability()
    {
        foreach (var tile in tiles)
        {
            tile.IsEnabled = scene.Selected.Count > 0 &&
                (temperature.HasSources || tile.Tag is not LightingPreset { Id: nameof(EasyEffect.StatusDisplay) });
            tile.Opacity = tile.IsEnabled ? 1 : .5;
        }
    }

    private void UpdateValues()
    {
        BrightnessValue.Text = Brightness.IsEnabled ? $"{Brightness.Value:0}%" : "—";
        BrightnessRow.Subtitle = Brightness.IsEnabled && Draft.Brightness == 0 ? "亮度为 0，灯光将熄灭" : null;
        SpeedValue.Text = $"{Draft.Speed}";
        SensitivityValue.Text = $"{Draft.Sensitivity}";
        DirectionSelector.SelectedIndex = Draft.Direction;
        if (scene.IsSpatial) UpdateMapColors();
    }

    private void AddSwatches()
    {
        Color[] colors = [Colors.Red, Colors.DarkOrange, Colors.Gold, Colors.LimeGreen,
            Colors.Turquoise, Colors.DeepSkyBlue, Colors.MediumPurple, Colors.White];
        for (var i = 0; i < 4; i++) SwatchGrid.ColumnDefinitions.Add(new());
        for (var i = 0; i < 2; i++) SwatchGrid.RowDefinitions.Add(new());
        for (var i = 0; i < colors.Length; i++)
        {
            var color = colors[i];
            var button = new Button
            {
                Width = (double)Application.Current.Resources["AppButtonHeight"], Padding = new Thickness(0),
                CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(0),
                Content = new Microsoft.UI.Xaml.Shapes.Ellipse
                {
                    Width = 22, Height = 22, Fill = new SolidColorBrush(color),
                    Style = (Style)Application.Current.Resources["ColorSampleStyle"]
                }
            };
            AutomationProperties.SetName(button, $"#{color.R:X2}{color.G:X2}{color.B:X2}");
            button.Click += (_, _) => Pick(color);
            Grid.SetRow(button, i / 4);
            Grid.SetColumn(button, i % 4);
            SwatchGrid.Children.Add(button);
        }
    }

    private void Pick(Color color)
    {
        var rgb = new RgbColor(color.R, color.G, color.B);
        if (syncing || scene.EditingPreset?.Color != true || Draft.Color == rgb) return;
        Draft.Color = rgb;
        DisplayColor();
        Edit();
    }

    private void DisplayColor()
    {
        var wasSyncing = syncing;
        syncing = true;
        var color = Draft.Color;
        Sample.Fill = Paint(color.R, color.G, color.B);
        Hex.Text = color.Hex;
        var selected = Color.FromArgb(255, color.R, color.G, color.B);
        if (Wheel.Color != selected) Wheel.Color = selected;
        if (Picker.Color != selected) Picker.Color = selected;
        syncing = wasSyncing;
    }

    private void Fit(double width)
    {
        if (width <= 0) return;
        AdaptiveGrid.Arrange(Effects, width, 86, 10);
        Grid.SetRow(TurnOff, width < 342 ? 1 : 0);
        ClockwiseArrow.Visibility = CounterclockwiseArrow.Visibility = Visible(width >= 256);
    }

    private void OnColorToolsSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var narrow = args.NewSize.Width < 308;
        ColorTools.ColumnSpacing = narrow ? 0 : 20;
        ColorTools.RowSpacing = narrow ? 12 : 0;
        Wheel.HorizontalAlignment = narrow ? HorizontalAlignment.Center : HorizontalAlignment.Right;
        Grid.SetColumn(SwatchGrid, narrow ? 0 : 1);
        Grid.SetRow(SwatchGrid, narrow ? 1 : 0);
    }

    private void LoadChannel()
    {
        if (Channel.SelectedItem is not ComboBoxItem item) return;
        loadingChannel = true;
        var points = scene.Layout[(int)item.Tag].Points;
        var first = points.FirstOrDefault();
        var last = points.LastOrDefault();
        var vertical = Math.Abs(last.Y - first.Y) > Math.Abs(last.X - first.X);
        OrientationBox.SelectedIndex = vertical ? 1 : 0;
        Offset.Value = vertical ? first.X : first.Y;
        Offset.Header = vertical ? "水平位置" : "垂直位置";
        Reverse.IsChecked = vertical ? first.Y > last.Y : first.X > last.X;
        loadingChannel = false;
    }

    private void Rearrange()
    {
        if (loadingChannel || Channel.SelectedItem is not ComboBoxItem item) return;
        var vertical = OrientationBox.SelectedIndex == 1;
        Offset.Header = vertical ? "水平位置" : "垂直位置";
        scene.Arrange((int)item.Tag, vertical, (int)Offset.Value, Reverse.IsChecked == true);
        DrawLayout();
        Edit();
    }

    private void DrawLayout()
    {
        var w = Map.ActualWidth;
        var h = Map.ActualHeight;
        if (w <= 6 || h <= 6) return;
        var lines = new GeometryGroup();
        for (var i = 0; i <= 10; i++)
        {
            var x = 3 + (w - 6) * i / 10;
            var y = 3 + (h - 6) * i / 10;
            lines.Children.Add(new LineGeometry { StartPoint = new(x, 3), EndPoint = new(x, h - 3) });
            lines.Children.Add(new LineGeometry { StartPoint = new(3, y), EndPoint = new(w - 3, y) });
        }
        Guides.Data = lines;
        var dots = new GeometryGroup { FillRule = FillRule.Nonzero };
        foreach (var p in scene.ActiveChannels.SelectMany(c => c.Points).Distinct())
            dots.Children.Add(new EllipseGeometry { Center = new Point(3 + p.X * (w - 6) / 99, h - 3 - p.Y * (h - 6) / 99), RadiusX = 2.6, RadiusY = 2.6 });
        Leds.Data = dots;
        EmptyMap.Visibility = Visible(dots.Children.Count == 0);
    }

    private void UpdateMapColors()
    {
        var spectrum = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(1, .3) };
        Color[] colors = [Colors.DeepSkyBlue, Colors.Turquoise, Colors.Gold, Colors.Coral, Colors.HotPink, Colors.MediumPurple];
        for (var i = 0; i < colors.Length; i++) spectrum.GradientStops.Add(new() { Color = colors[i], Offset = (double)i / (colors.Length - 1) });
        var rgb = Draft.Color;
        Leds.Fill = scene.EditingPreset?.Color == true ? Paint(rgb.R, rgb.G, rgb.B) : spectrum;
        Leds.Opacity = scene.LightsOff || !Brightness.IsEnabled ? .25 : .35 + .65 * Draft.Brightness;
    }
}
