using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using OiGame.Configuration;
using OiGame.Lighting;
using OiGame.Monitoring;

namespace OiGame.App;

public sealed partial class MainWindow
{
    private string? _lightingConflict;
    private bool _restoreLightingOnRetry;
    private Action? _detachLightingView;

    private void OnLightingConflictSizeChanged(object sender, SizeChangedEventArgs args) =>
        LightingConflictIcon.Visibility = args.NewSize.Width < 390 ? Visibility.Collapsed : Visibility.Visible;

    private async Task RestartLightingAsync()
    {
        var previous = _lighting;
        _lighting = null;
        if (previous != null) await previous.DisposeAsync();
        _shutdown.Token.ThrowIfCancellationRequested();
        _lighting = new LightingCoordinator(new ManagedLightingBackend(_lightingPreferences.EnabledFamilies(),
            message => DiagnosticsLog.Write("Lighting", message),
            _lightingPreferences.LoadDramLighting ? MemoryLighting.Discover : null,
            gpuPerformanceMode: _lightingPreferences.GpuPerformanceMode));
        if (previous == null || !_resumeLighting) await _lighting.InitializeAsync(_shutdown.Token);
    }

    private async Task HandleLightingConflictAsync(LightingBusyException conflict)
    {
        var lighting = _lighting;
        _lighting = null;
        _lightingConflict = UserFeedback.Failure(conflict, "请退出其他灯效软件后重试。");
        SetConnectionStatus(ConnectionStatus.LightingConflict);
        Log("灯效", $"{conflict.Message}已跳过灯效连接，硬件监控继续运行。");
        if (lighting == null) return;
        try { await lighting.DisposeAsync(); }
        catch (Exception ex) { Log("灯效清理", ex.ToString()); }
    }

    private async Task UpdateLightingConnectionAsync(Func<Task> initialize)
    {
        var conflict = await DeviceStartup.TryInitializeLightingAsync(initialize);
        if (conflict != null) await HandleLightingConflictAsync(conflict);
    }

    private async Task RetryLightingAsync()
    {
        if (_lightingConflict == null) return;
        DismissToast();
        await UpdateLightingConnectionAsync(RestartLightingAsync);
        if (_closing) return;
        if (_lighting != null)
        {
            _lightingConflict = null;
            SetConnectionStatus(ConnectionStatus.Connected);
            Log("灯效", $"已重新连接，灯效设备 {_lighting.Devices.Count}。");
            var restore = _restoreLightingOnRetry && _profile.Lighting.RestoreOnLaunch;
            _restoreLightingOnRetry = false;
            if (restore)
            {
                var scenes = new DeviceStartup.SceneRestore(ApplyProfileRequestsAsync, _shutdown.Token);
                await scenes.ApplyImmediateAsync(PrepareProfileRequests);
                await scenes.ApplyTemperatureAsync(_monitor?.LastSnapshot);
                if (scenes.Error != null) ReportRestoreError(scenes.Error);
            }
        }
        else Show("", "灯效设备仍被占用。", InfoBarSeverity.Warning);
        if (!_closing) Render();
    }

    private void ReportRestoreError(Exception error)
    {
        Log("恢复灯效", error.ToString());
        Show("已连接但部分灯效未能恢复", UserFeedback.Failure(error, "请在「配置文件」中重新应用灯效。"), InfoBarSeverity.Warning);
    }

    private void SaveLightingPreferences(LightingPreferences preferences)
    {
        _lightingPreferences = preferences;
        try { preferences.Save(_store.DataDirectory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log("灯效设置", ex.Message);
            Show("未能保存灯效设置", "本次更改仅在当前运行期间有效。", InfoBarSeverity.Warning);
        }
    }

    private void ShowLightingConflictTip()
    {
        if (_lightingPreferences.ConflictTipShown) return;
        PageContent.Children.Add(new InfoBar
        {
            IsOpen = true, IsClosable = true, Severity = InfoBarSeverity.Warning,
            Message = "如果同时使用其他灯效软件，请在设置中关闭「加载内存灯光」以避免冲突。",
            ActionButton = PageAction("前往设置", () => { Navigate("settings"); return Task.CompletedTask; })
        });
        SaveLightingPreferences(_lightingPreferences with { ConflictTipShown = true });
    }

    private SettingsRow DramLightingRow()
    {
        const string label = "加载内存灯光";
        const string description = "仅发现 Windows 动态光效公开的内存设备。使用其他灯效软件时请关闭。";
        var toggle = new ToggleSwitch { IsOn = _lightingPreferences.LoadDramLighting, OnContent = "开", OffContent = "关", MinWidth = 0 };
        AutomationProperties.SetName(toggle, label);
        AutomationProperties.SetHelpText(toggle, description);
        toggle.Toggled += async (_, _) =>
        {
            var enabled = toggle.IsOn;
            if (enabled == _lightingPreferences.LoadDramLighting) return;
            toggle.IsEnabled = false;
            await Run(async () =>
            {
                SaveLightingPreferences(_lightingPreferences with { LoadDramLighting = enabled });
                if (_lighting != null) await UpdateLightingConnectionAsync(RestartLightingAsync);
            }, "无法重新连接灯效设备，请在灯效页点击「重新查找设备」。");
            toggle.IsEnabled = true;
        };
        return new SettingsRow("\uEA80", label, description, toggle);
    }

    private SettingsRow GpuPerformanceModeRow()
    {
        const string label = "显卡性能模式";
        const string description = "开启后，显卡灯光使用单色 RGB，减少显卡在 RGB 上的性能消耗。";
        var toggle = new ToggleSwitch { IsOn = _lightingPreferences.GpuPerformanceMode, OnContent = "开", OffContent = "关", MinWidth = 0 };
        AutomationProperties.SetName(toggle, label);
        AutomationProperties.SetHelpText(toggle, description);
        toggle.Toggled += async (_, _) =>
        {
            var enabled = toggle.IsOn;
            if (enabled == _lightingPreferences.GpuPerformanceMode) return;
            toggle.IsEnabled = false;
            await Run(async () =>
            {
                SaveLightingPreferences(_lightingPreferences with { GpuPerformanceMode = enabled });
                if (_lighting != null) await _lighting.SetGpuPerformanceModeAsync(enabled, _shutdown.Token);
            }, "未能更新显卡灯光，请重新应用灯效。", allowDuringStartup: true);
            toggle.IsEnabled = true;
        };
        return new SettingsRow("\uE7F4", label, description, toggle);
    }

    private sealed record ChannelEditor(DeviceKey Key, int Index, ToggleSwitch Enabled, NumberBox Length, ComboBox Order,
        NumberBox R, NumberBox G, NumberBox B, NumberBox X1, NumberBox Y1, NumberBox X2, NumberBox Y2,
        ToggleSwitch RebuildLayout, IReadOnlyList<LedPoint> SavedPoints);

    // Render can replace a page without navigation (e.g. after rediscovery).
    // Break WinUI callback references before removing the old controls.
    private void ReleaseLightingEditors()
    {
        _detachLightingView?.Invoke();
        _detachLightingView = null;
        _temperatureEditor?.Detach();
        _temperatureEditor = null;
        _channelEditors.Clear();
        _mode = _effect = null;
        _brightness = null;
        _speed = _fps = _sensitivity = null;
        _color = null;
    }

    private void RenderBasicLighting()
    {
        var lighting = _lighting;
        if (lighting == null) return;
        var scene = new BasicLightingScene(lighting.Devices, _profile.Lighting, _lightingSelection, lighting.LastSubmitted);
        var view = new BasicLightingView();
        var temperature = CreateTemperatureEditor();
        temperature.SourcesAvailable += () => view.TemperatureAvailable(lighting.LastSubmitted);
        var page = AddSettingsGroups(DeviceRow(scene.Devices, scene.Available, scene.Selected, view.SelectionChanged), view);
        void Schedule(LightingRequest request, bool immediate)
        {
            // Cover the debounce interval too. The first sample may arrive before submission.
            _startupLighting?.Supersede(request);
            var (sensor, minimum, maximum) = temperature.Value;
            _edits.Schedule(() => Run(async () =>
            {
                if (lighting != _lighting || !PageContent.Children.Contains(page) ||
                    !ReferenceEquals(request, scene.Pending) || !scene.Selected.SetEquals(request.DeviceKeys)) return;
                var submitted = false;
                try
                {
                    var command = request.UsesTemperature
                        ? WithTemperature(request, sensor, minimum, maximum) : request;
                    submitted = await SubmitLightingAsync(command, command.Effect is DeviceLighting);
                }
                finally { view.Complete(request, submitted); }
            }, failure: "灯效应用失败，请重新选择设备后再试。", allowClosing: true, allowDuringStartup: true), immediate);
        }
        _detachLightingView = view.Detach;
        view.Configure(scene, temperature, Schedule);
    }

    private SettingsRow DeviceRow(IReadOnlyList<LightingDevice> devices, IReadOnlySet<DeviceKey> available,
        HashSet<DeviceKey> selected, Action? changed = null)
    {
        string? Hint() => devices.Count == 0
            ? "没有找到支持灯效的设备。重新查找会向七彩虹显卡发送灯效控制器型号查询。"
            : selected.Count == 0 && changed != null ? "请先选择可用设备。可在高级灯效中检查通道。" : null;
        var refresh = Action("重新查找设备", RefreshLightingAsync, allowDuringStartup: true);
        var row = new SettingsRow("\uE772", "设备", Hint(), refresh);

        void CommitSelection()
        {
            _startupLighting?.KeepDevices(selected.Contains);
            row.Subtitle = Hint();
            try { _lightingSelection.Save(_store.DataDirectory, available, selected); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log("灯效设备选择", ex.Message);
                Show("未能保存设备选择", "本次选择仅在当前运行期间有效。", InfoBarSeverity.Warning);
            }
            changed?.Invoke();
        }

        foreach (var device in devices)
        {
            var key = device.Key;
            var enabled = available.Contains(key);
            var detail = !device.HasStableIdentity ? "设备标识不唯一" : !enabled ? "无可用通道" : $"{device.Channels.Count} 通道";
            var name = BasicLightingScene.DeviceName(device);
            var check = new CheckBox
            {
                Content = Text(name),
                HorizontalAlignment = HorizontalAlignment.Stretch, MinWidth = 0,
                IsChecked = selected.Contains(key), IsEnabled = enabled
            };
            AutomationProperties.SetName(check, name);
            AutomationProperties.SetHelpText(check, detail);
            ToolTipService.SetToolTip(check, detail);
            check.Click += (_, _) =>
            {
                if (check.IsChecked == true) selected.Add(key);
                else selected.Remove(key);
                CommitSelection();
            };
            row.AddSubItem().AddDetail(check);
        }
        row.ShowSubItems(devices.Count > 0);
        return row;
    }

    private async Task RefreshLightingAsync()
    {
        if (_lighting == null) return;
        _startupLighting?.CancelTemperature();
        await UpdateLightingConnectionAsync(() => _lighting.RefreshAsync(_shutdown.Token, queryIdentity: true));
        if (!_closing) Render();
    }

    private static bool IsTemperatureSource(SensorSample sensor) =>
        sensor.Quality == SampleQuality.Valid && sensor.Value.HasValue &&
        sensor.Metric is "cpu.temperature" or "gpu.temperature";

    private IEnumerable<(string Key, string Name)> TemperatureSources() =>
        (_snapshot?.Sensors ?? []).Where(IsTemperatureSource)
            .Select(s => ($"{s.DeviceId}|{s.Metric}", $"{s.RawGroup} {s.DisplayName}"));

    private TemperatureEditor CreateTemperatureEditor() =>
        _temperatureEditor = new(_profile.Lighting.TemperatureEffect, _connecting ? [] : TemperatureSources());

    private void RefreshTemperatureSources()
    {
        if (!_connecting && _temperatureEditor is { HasSources: false } editor)
            editor.LoadSources(TemperatureSources());
    }

    private static void SetLightingOptions(ComboBox box, IEnumerable<(string Id, string Name)> options, string selected)
    {
        box.Items.Clear();
        foreach (var (id, name) in options)
            box.Items.Add(new ComboBoxItem { Content = name, Tag = id });
        box.SelectedValue = selected;
        if (box.SelectedIndex < 0) box.SelectedIndex = 0;
    }

    private static NumberBox Number(double value, double min, double max) => new()
    {
        Minimum = min, Maximum = max, Value = value,
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
    };

    private void RenderAdvancedLighting()
    {
        if (_lighting == null) return;
        var available = _lighting.Devices.Where(d => d.HasStableIdentity && d.Channels.Count > 0).Select(d => d.Key).ToHashSet();
        var selected = _lightingSelection.Restore(available);
        var settings = BasicLightingScene.EditorSettings(_profile.Lighting);
        var bound = settings.Devices.Where(d => selected.Contains(new(Enum.Parse<DeviceFamily>(d.Family), d.DeviceId))).ToList();
        var initialMode = bound.Count > 0 && bound.All(d => d.Mode == bound[0].Mode) && bound[0].Mode is "DeviceCalc" or "SpaceCalc"
            ? bound[0].Mode : "EasyCalc";
        var easy = initialMode == "DeviceCalc" ? bound[0].DeviceEffect! : settings.EasyEffect;
        var space = initialMode == "SpaceCalc" ? settings.SpaceEffect : null;
        _mode = new ComboBox { MinWidth = 112, SelectedValuePath = nameof(ComboBoxItem.Tag) };
        AutomationProperties.SetName(_mode, "计算模式");
        SetLightingOptions(_mode, ((string, string)[])[
            (nameof(CalculationMode.DeviceCalc), "单独调控"),
            (nameof(CalculationMode.EasyCalc), "全局灯控"),
            (nameof(CalculationMode.SpaceCalc), "空间灯控")
        ], initialMode);
        _effect = new ComboBox { MinWidth = 112, SelectedValuePath = nameof(ComboBoxItem.Tag) };
        AutomationProperties.SetName(_effect, "灯效");
        var temperature = CreateTemperatureEditor();
        // A queued click may run after navigation or a refresh replaced this editor.
        Task SubmitAsync(bool sleep) => _lighting != null && ReferenceEquals(_temperatureEditor, temperature)
            ? SubmitLightingAsync(EditorRequest(selected, sleep), sleep) : Task.CompletedTask;
        var apply = Action("应用灯效", () => SubmitAsync(false), true, allowDuringStartup: true);
        void UpdateTemperatureControls()
        {
            foreach (var item in _effect.Items.OfType<ComboBoxItem>())
                if (item.Tag as string == nameof(EasyEffect.StatusDisplay)) item.IsEnabled = temperature.HasSources;
            apply.IsEnabled = temperature.HasSources || _effect.SelectedValue as string != nameof(EasyEffect.StatusDisplay);
        }
        temperature.SourcesAvailable += UpdateTemperatureControls;
        void SetEffects(string mode, string selectedId)
        {
            SetLightingOptions(_effect, LightingPreset.ForAdvancedMode(mode).Select(p => (p.Id, p.Name)), selectedId);
            UpdateTemperatureControls();
        }
        SetEffects(initialMode, space?.Type ?? easy.Type);
        _brightness = new Slider { Maximum = 100, Value = Math.Round((space?.Brightness ?? easy.Brightness) * 100) };
        AutomationProperties.SetName(_brightness, "亮度百分比");
        var brightnessValue = Text($"{_brightness.Value:0}%", 14, true);
        brightnessValue.VerticalAlignment = VerticalAlignment.Center;
        brightnessValue.TextAlignment = TextAlignment.Right;
        void OnBrightnessChanged(object sender, RangeBaseValueChangedEventArgs args) =>
            brightnessValue.Text = $"{args.NewValue:0}%";
        _brightness.ValueChanged += OnBrightnessChanged;
        var brightness = new Grid { ColumnSpacing = 12 };
        brightness.ColumnDefinitions.Add(new());
        brightness.ColumnDefinitions.Add(new() { Width = new GridLength(44) });
        Grid.SetColumn(brightnessValue, 1);
        brightness.Children.Add(_brightness);
        brightness.Children.Add(brightnessValue);

        var parameters = new SettingsRow("\uEC4A", "动态参数", null);
        NumberBox AddParameter(string label, double value, double min, double max)
        {
            var input = Number(value, min, max);
            parameters.AddSubItem(SettingsRow.Field(label, input, 112));
            return input;
        }

        _speed = AddParameter("速度", Math.Clamp(space?.Speed ?? easy.Speed, 1, 5), 1, 5);
        _fps = AddParameter("帧率 (fps)", settings.FrameRate, 1, 60);
        _sensitivity = AddParameter("灵敏度", space?.Sensitivity ?? easy.Sensitivity, space == null ? 0 : 1, space == null ? 255 : 100);
        parameters.ShowSubItems(true);
        void OnModeChanged(object sender, SelectionChangedEventArgs args)
        {
            var mode = (string)_mode.SelectedValue;
            _sensitivity.Minimum = mode == "SpaceCalc" ? 1 : 0;
            _sensitivity.Maximum = mode == "SpaceCalc" ? 100 : 255;
            SetEffects(mode, nameof(EasyEffect.Rainbow));
        }
        _mode.SelectionChanged += OnModeChanged;

        var color = space?.Color ?? easy.Color;
        _color = new ColorPicker
        {
            Color = Windows.UI.Color.FromArgb(255, (byte)color[0], (byte)color[1], (byte)color[2]),
            IsAlphaEnabled = false, IsMoreButtonVisible = false, IsColorSliderVisible = true,
            IsHexInputVisible = true, IsColorChannelTextInputVisible = true, MaxWidth = 350
        };
        var colorButton = ColorButton(_color, out var detachColor);
        var effectRow = new SettingsRow("\uEA80", "灯效", null, _effect);
        void UpdateChromaControls()
        {
            var chroma = _effect.SelectedValue as string == nameof(EasyEffect.RazerConnect);
            _speed.IsEnabled = _sensitivity.IsEnabled = colorButton.IsEnabled = !chroma;
            effectRow.Subtitle = chroma ? "需要开启幻彩互联。" : null;
        }
        void OnEffectChanged(object sender, SelectionChangedEventArgs args)
        {
            UpdateChromaControls();
            UpdateTemperatureControls();
        }
        _effect.SelectionChanged += OnEffectChanged;
        _detachLightingView = () =>
        {
            _mode.SelectionChanged -= OnModeChanged;
            _effect.SelectionChanged -= OnEffectChanged;
            _brightness.ValueChanged -= OnBrightnessChanged;
            detachColor();
        };
        UpdateChromaControls();

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8, Margin = new Thickness(0, 9, 0, 0),
            Children =
            {
                Action("关闭选中灯光", () => SubmitAsync(true), allowDuringStartup: true),
                apply
            }
        };

        AddSettingsGroups(
            DeviceRow(_lighting.Devices, available, selected),
            SettingsGroup("效果设计",
                new SettingsRow("\uE713", "计算模式", null, _mode),
                effectRow,
                new SettingsRow("\uE706", "亮度", null, brightness) { EditorWidth = 356 },
                new SettingsRow("\uE790", "自定义颜色", null, colorButton),
                parameters,
                actions),
            SettingsGroup("更多设置",
                SettingsRow.Expandable("\uE9CA", "温度联动", "仅在「全局灯控」中选择「状态显示」时生效。", temperature.Rows),
                ChannelSettingsEditor(_lighting.Devices, settings)));
    }

    private static DropDownButton ColorButton(ColorPicker picker, out Action detach)
    {
        var swatch = new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 14, Height = 14, Style = (Style)Application.Current.Resources["ColorSampleStyle"]
        };
        var hex = new TextBlock { FontFamily = new FontFamily("Consolas"), VerticalAlignment = VerticalAlignment.Center };
        void UpdateColor()
        {
            var color = picker.Color;
            swatch.Fill = new SolidColorBrush(color);
            hex.Text = $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        }
        void OnColorChanged(ColorPicker sender, ColorChangedEventArgs args) => UpdateColor();
        picker.ColorChanged += OnColorChanged;
        detach = () => picker.ColorChanged -= OnColorChanged;
        UpdateColor();
        var button = new DropDownButton
        {
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { swatch, hex } },
            Height = (double)Application.Current.Resources["AppButtonHeight"],
            Flyout = new Flyout { Content = picker }
        };
        AutomationProperties.SetName(button, "自定义颜色");
        return button;
    }

    private Expander ChannelSettingsEditor(IReadOnlyList<LightingDevice> devices, LightingSettings settings)
    {
        static ToggleSwitch Switch(bool on) => new() { IsOn = on, OnContent = "开", OffContent = "关", MinWidth = 0 };

        var channels = new StackPanel { Style = (Style)Application.Current.Resources["SettingsGroupStyle"] };
        foreach (var (device, channel, saved) in LightingProfile.ChannelsFor(devices, settings))
        {
            var title = $"{BasicLightingScene.DeviceName(device)} / {channel.Name}";
            var enabled = Switch(saved?.Enabled ?? channel.Length > 0);
            AutomationProperties.SetName(enabled, $"启用{title}");
            var rows = new List<SettingsRow>();
            NumberBox AddNumber(string label, double value, double min, double max)
            {
                var input = Number(value, min, max);
                rows.Add(SettingsRow.Field(label, input, 112));
                return input;
            }

            var length = AddNumber("灯珠数", saved?.Length ?? channel.Length, 0, Math.Min(100, channel.MaximumLength));
            var order = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = new[] { "RGB", "RBG", "GRB", "GBR", "BRG", "BGR" },
                SelectedItem = saved == null ? channel.DefaultOrder : string.Concat(saved.RgbOrder)
            };
            if (order.SelectedIndex < 0) order.SelectedIndex = 0;
            rows.Add(SettingsRow.Field("RGB 顺序", order, 112));
            var r = AddNumber("R 增益", saved?.Calibration.R ?? 1, .25, 1);
            var g = AddNumber("G 增益", saved?.Calibration.G ?? 1, .25, 1);
            var b = AddNumber("B 增益", saved?.Calibration.B ?? 1, .25, 1);

            var points = saved?.Points.Select(p => new LedPoint(p.X, p.Y)).ToArray() ?? [];
            var first = points.FirstOrDefault();
            var last = points.LastOrDefault(new LedPoint(99, 99));
            var rebuild = Switch(points.Length == 0);
            const string layoutHint = "关闭时保留已保存的坐标。坐标数量与灯珠数不一致时，仍会按起终点重建布局。";
            AutomationProperties.SetHelpText(rebuild, layoutHint);
            ToolTipService.SetToolTip(rebuild, layoutHint);
            rows.Add(SettingsRow.Field("按起终点重建直线布局", rebuild));
            var x1 = AddNumber("起点 X", first.X, 0, 99);
            var y1 = AddNumber("起点 Y", first.Y, 0, 99);
            var x2 = AddNumber("终点 X", last.X, 0, 99);
            var y2 = AddNumber("终点 Y", last.Y, 0, 99);

            _channelEditors.Add(new(device.Key, channel.Index, enabled, length, order, r, g, b, x1, y1, x2, y2, rebuild, points));
            channels.Children.Add(SettingsRow.Expandable("\uEA80", title, null, rows, enabled));
        }
        if (channels.Children.Count == 1) ((Expander)channels.Children[0]).IsExpanded = true;
        var editor = SettingsRow.Expandable("\uECA5", "通道、颜色校正与空间布局", null, channels);
        editor.Padding = new Thickness(4);
        editor.IsEnabled = channels.Children.Count > 0;
        return editor;
    }

    private LightingRequest EditorRequest(IReadOnlySet<DeviceKey> selected, bool sleep)
    {
        var keys = _lighting!.Devices.Select(d => d.Key).Where(selected.Contains).ToArray();
        var mode = sleep ? CalculationMode.DeviceCalc : Enum.Parse<CalculationMode>((string)_mode!.SelectedValue);
        var settings = _profile.Lighting;
        var direction = mode switch
        {
            _ when sleep => 0,
            CalculationMode.DeviceCalc => settings.Devices.FirstOrDefault(d => d.Mode == "DeviceCalc" &&
                keys.Contains(new(Enum.Parse<DeviceFamily>(d.Family), d.DeviceId)))?.DeviceEffect?.Direction ?? 0,
            CalculationMode.SpaceCalc => settings.SpaceEffect.Direction,
            _ => settings.EasyEffect.Direction
        };
        var c = _color!.Color;
        var channels = _channelEditors.Where(e => keys.Contains(e.Key)).Select(e =>
        {
            var length = checked((int)e.Length.Value);
            return new ChannelConfiguration
            {
                Device = e.Key, ChannelIndex = e.Index, Enabled = e.Enabled.IsOn, Length = length,
                ColorOrder = (string)e.Order.SelectedItem, Gain = new((float)e.R.Value, (float)e.G.Value, (float)e.B.Value),
                Points = !e.RebuildLayout.IsOn && e.SavedPoints.Count == length ? e.SavedPoints : Enumerable.Range(0, length).Select(i =>
                {
                    double t = length <= 1 ? 0 : (double)i / (length - 1);
                    return new LedPoint((int)Math.Round(e.X1.Value + (e.X2.Value - e.X1.Value) * t), (int)Math.Round(e.Y1.Value + (e.Y2.Value - e.Y1.Value) * t));
                }).ToArray()
            };
        }).ToArray();
        var request = new LightingRequest
        {
            DeviceKeys = keys, Channels = channels, ExpectedGeneration = _lighting.Devices.FirstOrDefault()?.Generation,
            Effect = LightingDraft.CreateEffect(mode, sleep ? nameof(EasyEffect.Sleep) : (string)_effect!.SelectedValue,
                new(c.R, c.G, c.B), (float)_brightness!.Value / 100, checked((int)_speed!.Value),
                checked((int)_sensitivity!.Value), Math.Clamp(direction, 0, 1), checked((int)_fps!.Value), channels)
        };
        if (!request.UsesTemperature) return request;
        var (sensor, minimum, maximum) = _temperatureEditor!.Value;
        return WithTemperature(request, sensor, minimum, maximum);
    }

    private LightingRequest WithTemperature(LightingRequest request, string? key, double minimum, double maximum,
        MonitoringSnapshot? sample = null)
    {
        if (key == null) throw new ActionRequiredException("请先选择温度来源。");
        if (!double.IsFinite(minimum) || !double.IsFinite(maximum) || minimum >= maximum)
            throw new ActionRequiredException(UserFeedback.Lighting(LightingIssue.TemperatureRange));
        var sensor = (sample ?? _snapshot)?.Sensors.FirstOrDefault(s => IsTemperatureSource(s) &&
            $"{s.DeviceId}|{s.Metric}" == key)
            ?? throw new ActionRequiredException(UserFeedback.Lighting(LightingIssue.TemperatureSource));
        return request.WithTemperature(BindTemperature(key, checked((int)minimum), checked((int)maximum)),
            new(key, sensor.Value!.Value, sensor.ObservedAtUtc, true));
    }

    private async Task<bool> SubmitLightingAsync(LightingRequest request, bool sleep)
    {
        var result = await _lighting!.ApplyAsync(request);
        if (!result.WasSubmitted)
        {
            Show("灯效应用失败", UserFeedback.Lighting(result), InfoBarSeverity.Warning);
            Log("灯效", $"{result.State}: {result.Diagnostic}");
            return false;
        }
        _startupLighting?.Supersede(request);
        if (!sleep)
        {
            var lighting = LightingProfile.WithScene(_profile.Lighting, request);
            if (!await AutoSaveProfileAsync(_profile with { Lighting = lighting }))
            {
                Show("已应用灯效，但未保存配置", _profileWarning!, InfoBarSeverity.Warning);
                return true;
            }
        }
        Show(sleep ? "已关闭灯效" : "已应用灯效", "", InfoBarSeverity.Success);
        return true;
    }

    private List<LightingRequest> PrepareProfileRequests()
    {
        if (_lighting == null) throw new ActionRequiredException("请先连接灯效设备。");
        CheckProfile(ProfileValidator.Validate(_profile));
        return LightingProfile.RestoreScenes(_profile.Lighting, _lighting.Devices,
            key => _lightingPreferences.Allows(key.Family) && _lightingSelection.Includes(key));
    }

    private async Task ApplyProfileRequestsAsync(List<LightingRequest> requests, MonitoringSnapshot? sample)
    {
        var lighting = _lighting ?? throw new ActionRequiredException("请先连接灯效设备。");
        // Validate the entire batch before its first write. Manual application is a single batch.
        for (var i = 0; i < requests.Count; i++)
        {
            if (requests[i].UsesTemperature)
            {
                var t = _profile.Lighting.TemperatureEffect;
                requests[i] = WithTemperature(requests[i], t.SourceDeviceKey, t.MinimumCelsius, t.MaximumCelsius, sample);
            }
            LightingValidation.Validate(requests[i], lighting.Devices);
        }
        foreach (var request in requests)
        {
            var result = await lighting.ApplyAsync(request, _shutdown.Token);
            var status = $"{request.DeviceKeys[0]}: {result.State}";
            Log("恢复", result.WasSubmitted ? status : $"{status} {result.Diagnostic}");
            if (!result.WasSubmitted) throw new ActionRequiredException(UserFeedback.Lighting(result), result.Diagnostic);
        }
    }

    private async Task ApplyProfileAsync()
    {
        var requests = PrepareProfileRequests();
        await ApplyProfileRequestsAsync(requests, _snapshot);
        foreach (var request in requests) _startupLighting?.Supersede(request);
        if (requests.Count == 0)
        {
            var hint = _profile.Lighting.Devices.Count == 0 ? "请先在「灯效」中选择设备并应用灯效。"
                : !_lightingPreferences.LoadDramLighting && _profile.Lighting.Devices.All(d => d.Family == nameof(DeviceFamily.DRAM))
                    ? "如需控制内存条，请在设置中开启「加载内存灯光」。"
                    : "请在「灯效」中勾选配置里的设备。";
            Show("无可用设备", hint, InfoBarSeverity.Warning);
        }
        else Show("配置应用完成", "已应用。", InfoBarSeverity.Success);
    }

    private TemperatureBinding BindTemperature(string key, int minimum, int maximum)
    {
        var t = _profile.Lighting.TemperatureEffect;
        return new(key, minimum, maximum, (int)MonitorOptions.StaleAfter.TotalMilliseconds)
        {
            LowColor = new((byte)t.LowColor[0], (byte)t.LowColor[1], (byte)t.LowColor[2]),
            NormalColor = new((byte)t.NormalColor[0], (byte)t.NormalColor[1], (byte)t.NormalColor[2]),
            HighColor = new((byte)t.HighColor[0], (byte)t.HighColor[1], (byte)t.HighColor[2]),
            SleepOnStale = t.OnStale == "sleep"
        };
    }
}
