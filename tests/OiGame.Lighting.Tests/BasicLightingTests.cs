using OiGame.App;
using OiGame.Configuration;
using OiGame.Lighting;

internal static class BasicLightingTests
{
    public static async Task Run(Action<bool, string> check)
    {
        var gpu = new DeviceKey(DeviceFamily.GCard, "gpu");
        var usb = new DeviceKey(DeviceFamily.USBLED, "strip");
        LightingDevice[] devices =
        [
            new(gpu, "GPU", [new(3, "top", 3, 100), new(4, "empty", 0, 0)], 8, true),
            new(usb, "Strip", [new(0, "main", 100, 100)], 8, true),
            new(new(DeviceFamily.DRAM, ""), "Unknown", [new(1, "led", 1, 50)], 8, true, HasStableIdentity: false)
        ];
        LightingSettings settings = new()
        {
            FrameRate = 24,
            EasyEffect = new() { Type = "Rainbow", Color = [1, 2, 3], Brightness = 0, Direction = 1, Sensitivity = 255 },
            SpaceEffect = new() { Type = "Energy", Color = [4, 5, 6], Brightness = .75, Speed = 3 },
            Devices = [new() { Family = "GCard", DeviceId = "gpu", Mode = "EasyCalc", Channels = [new()
            {
                Index = 3, Length = 3, RgbOrder = ["G", "R", "B"], Calibration = new() { R = .5 },
                Points = [new(1, 1), new(3, 4), new(1, 8)]
            }]}]
        };
        RestoreChecks(check, devices, settings);
        var unbound = new LightingSettings
        {
            EasyEffect = new() { Type = "Static", Brightness = 0, Speed = 0 },
            SpaceEffect = new() { Brightness = 0 }
        };
        check(BasicLightingScene.DeviceName(devices[0]) == "GPU" &&
              BasicLightingScene.DeviceName(devices[1] with { Name = "" }) == "USB LED",
            "Device labels keep model names and fall back to a localized family name");
        check(Enum.GetValues<DeviceFamily>().Select(family =>
                  BasicLightingScene.DeviceName(devices[0] with { Key = new(family, "id"), Name = family.ToString() }))
              .SequenceEqual(["显卡", "主板", "内存", "控制盒", "键盘", "USB LED"]),
            "All six generic device labels are localized without changing SDK keys");
        check(BasicLightingScene.EditorSettings(unbound with { RestoreOnLaunch = false }).RestoreOnLaunch &&
              !BasicLightingScene.EditorSettings(settings with { RestoreOnLaunch = false }).RestoreOnLaunch,
            "New bindings get automatic restoration while existing scenes keep their opt-out");
        var first = new BasicLightingScene(devices, unbound);
        check(first.Request(false).Effect is GlobalLighting { Parameters: { Brightness: 1, Speed: 1 } } && unbound.EasyEffect.Brightness == 0,
            "Unbound legacy zero starts at full brightness without modifying the profile");
        first.IsSpatial = true;
        check(first.Request(false).Effect is SpatialLighting { Parameters.Brightness: 1 }, "Unbound spatial zero starts at full brightness");
        first.Current.Brightness = 0;
        check(first.Request(false).Effect is SpatialLighting { Parameters.Brightness: 0 }, "Explicit zero during editing is respected");
        check(BasicLightingScene.EditorSettings(new()).EasyEffect.Brightness == 1 &&
              BasicLightingScene.EditorSettings(unbound with { EasyEffect = new() { Brightness = .35 } }).EasyEffect.Brightness == .35,
            "Advanced editor defaults to full brightness and preserves nonzero imports");
        SelectionChecks(check, devices, settings);
        LightingPreferenceChecks(check);
        await TabChecks(check, devices, settings);
        await ProfileChecks(check, devices, unbound);

        var scene = new BasicLightingScene(devices, settings);
        var global = scene.Request(false);
        LightingValidation.Validate(global, devices);
        check(global.DeviceKeys.SequenceEqual([gpu, usb]) && global.ExpectedGeneration == 8, "Basic selection excludes unstable identities and captures enumeration");
        check(global.Effect is GlobalLighting { Parameters: { Brightness: 0, Direction: 1, Sensitivity: 255, LedCount: 3, Fps: 24 } } && global.Parameters.Color == new RgbColor(1, 2, 3), "Global zero brightness and full parameter ranges survive");
        check(global.Channels[0] is { ColorOrder: "GRB", Gain.R: .5f } && !global.Channels[1].Enabled, "Preserve calibration and skip empty channels");
        check(global.Channels[2].Points.Count == 0, "Global edits leave unconfigured spatial points alone");
        scene.Current.Effect = LightingPreset.Global.Single(p => p.Id == "Static");
        scene.Current.Color = new(10, 20, 30);
        scene.Current.Effect = LightingPreset.Global.Single(p => p.Id == "Breath");
        scene.Current.Color = new(80, 90, 100);
        scene.Current.Effect = LightingPreset.Global.Single(p => p.Id == "Static");
        check(scene.Request(false).Parameters.Color == new RgbColor(10, 20, 30), "Custom color remembered per preset in one session");
        var savedSpace = settings with { Devices = [settings.Devices[0] with { Mode = "SpaceCalc" }] };
        check(new BasicLightingScene(devices, savedSpace).IsSpatial, "Reopen a spatial scene on the spatial tab");
        scene.Current.Brightness = .4;
        scene.IsSpatial = true;
        var spatial = scene.Request(false);
        LightingValidation.Validate(spatial, devices);
        check(spatial.Effect is SpatialLighting { Parameters: { Effect: SpaceEffect.Energy, Brightness: .75f, Speed: 3, Fps: 24 } } && spatial.Parameters.Color == new RgbColor(4, 5, 6), "Spatial mode uses its own settings");
        check(spatial.Channels[0].Points.SequenceEqual(global.Channels[0].Points), "Existing non-linear coordinates preserved");
        check(spatial.Channels[2].Points.Count == 100 && spatial.Channels[2].Points[^1].X == 99, "Fresh layout covers the full strip within bounds");
        scene.Arrange(0, true, 8, true);
        var adjusted = scene.Request(false);
        check(adjusted.Channels[0].Points.SequenceEqual([new LedPoint(8, 99), new(8, 50), new(8, 0)]), "Reversed vertical layout follows channel order");
        scene.Complete(adjusted, true);
        scene.IsSpatial = false;
        var back = scene.Request(false);
        check(back.Parameters.Brightness == .4f && back.Channels[0].Points.SequenceEqual(adjusted.Channels[0].Points), "Returning to global keeps draft and submitted layout");
        scene.ResetLayout(0);
        scene.IsSpatial = true;
        check(scene.Request(false).Channels[0].Points.SequenceEqual(global.Channels[0].Points), "Reset restores original custom path");
        scene.Selected.Remove(usb);
        var sleep = scene.Request(true);
        check(sleep.Effect is DeviceLighting { Parameters.Effect: EasyEffect.Sleep } && sleep.Channels.All(c => c.Device == gpu)
            && scene.Request(false).Effect is SpatialLighting { Parameters.Effect: SpaceEffect.Energy }, "Temporary power off targets only selection without losing preset");

        var modes = new Dictionary<DeviceKey, CalculationMode> { [gpu] = CalculationMode.SpaceCalc };
        check(NativeLightingBackend.EnteringSpace(spatial, modes).SequenceEqual([usb]), "Only newly participating devices require the space transition");
        modes[usb] = CalculationMode.SpaceCalc;
        check(NativeLightingBackend.EnteringSpace(adjusted, modes).Length == 0, "Spatial edits do not repeatedly issue Sleep");
        check(NativeLightingBackend.EnteringSpace(global, modes).Length == 0, "Global edits never issue the space transition");

        var available = Enum.GetValues<EasyEffect>().Except([EasyEffect.ImmersiveGameplay]);
        check(LightingPreset.Global.Select(p => p.Id).Order().SequenceEqual(available.Select(e => e.ToString()).Order()), "All supported global effects mapped exactly once");
        check(LightingPreset.Spatial.Select(p => p.Id).Order().SequenceEqual(Enum.GetNames<SpaceEffect>().Order()), "All spatial effects mapped exactly once");
        var deviceOptions = LightingPreset.ForAdvancedMode("DeviceCalc").ToArray();
        var globalOptions = LightingPreset.ForAdvancedMode("EasyCalc").ToArray();
        var spaceOptions = LightingPreset.ForAdvancedMode("SpaceCalc").ToArray();
        check(deviceOptions.Select(p => p.Id).SequenceEqual(LightingValidation.DeviceEffects.Select(e => e.ToString())) &&
              deviceOptions.All(LightingPreset.Global.Contains), "Advanced device effects keep their supported subset and order");
        check(globalOptions.SequenceEqual(LightingPreset.Global) &&
              spaceOptions.Select(p => p.Id).SequenceEqual(Enum.GetNames<SpaceEffect>()) &&
              spaceOptions.All(LightingPreset.Spatial.Contains), "Advanced effects reuse basic presets without changing IDs or order");
        check(globalOptions.Single(p => p.Id == "Music").Name == "音乐 A" &&
              globalOptions.Single(p => p.Id == "MusicA").Name == "音乐 B" &&
              spaceOptions.Single(p => p.Id == "Music").Name == "音阶瀑布", "Music labels depend on mode and original effect ID");
        foreach (var spatialMode in new[] { false, true })
        {
            scene.IsSpatial = spatialMode;
            foreach (var preset in scene.Current.Presets)
            {
                scene.Current.Effect = preset;
                var request = scene.Request(false);
                if (request.UsesTemperature)
                    request = request.WithTemperature(new("sensor"), new("sensor", 60, DateTimeOffset.UtcNow));
                LightingValidation.Validate(request, devices);
            }
        }
        check(new BasicLightingScene([], settings).Selected.Count == 0, "No fabricated devices in empty state");

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var values = new List<int>();
        var queue = new EditQueue();
        queue.Schedule(() => { values.Add(1); return release.Task; }, immediate: true);
        for (var i = 2; i <= 100; i++)
        {
            var value = i;
            queue.Schedule(() => { values.Add(value); return Task.CompletedTask; });
        }
        check(values.SequenceEqual([1]), "Power action submits immediately, concurrent edits wait");
        release.SetResult();
        await queue.Idle;
        check(values.SequenceEqual([1, 100]), "Burst coalesces into the latest value after a slow submission");
        queue.Schedule(() => { values.Add(101); return Task.CompletedTask; });
        queue.Schedule(() => { values.Add(102); return Task.CompletedTask; }, immediate: true);
        await queue.Idle;
        check(values.SequenceEqual([1, 100, 102]), "Power action supersedes a pending edit");
        queue.Schedule(() => { values.Add(103); return Task.CompletedTask; });
        queue.Schedule(() => { values.Add(104); return Task.CompletedTask; });
        await queue.FlushAsync();
        await queue.FlushAsync();
        check(values.SequenceEqual([1, 100, 102, 104]), "Leaving a page or closing saves the last pending edit exactly once");
    }

    private static void RestoreChecks(Action<bool, string> check, LightingDevice[] devices, LightingSettings settings)
    {
        var second = devices[0] with { Key = new(DeviceFamily.GCard, "gpu2") };
        var spatial = devices[0] with { Key = new(DeviceFamily.GCard, "gpu3") };
        LightingDevice[] inventory = [devices[0], devices[1], second, spatial];
        var first = settings.Devices.Single();
        var mixed = settings with
        {
            Devices = [first, new() { Family = "USBLED", DeviceId = "strip", Mode = "DeviceCalc",
                DeviceEffect = new() { Type = "Breath" } },
                first with { DeviceId = second.Key.DeviceId },
                first with { DeviceId = spatial.Key.DeviceId, Mode = "SpaceCalc" }]
        };
        var profile = new AppProfile { Lighting = mixed };
        var json = ProfileJson.Serialize(profile);
        var restored = ProfileJson.Deserialize(json)!.Lighting;
        var requests = LightingProfile.RestoreScenes(restored, inventory, _ => true);
        foreach (var request in requests) LightingValidation.Validate(request, inventory);
        check(requests is [{ Effect: DeviceLighting { Parameters.Effect: EasyEffect.Breath } },
            { Effect: GlobalLighting, DeviceKeys.Count: 2, Channels.Count: 2 },
            { Effect: SpatialLighting { Parameters.Effect: SpaceEffect.Energy } }],
            "Mixed v1 scenes restore independently with one request per shared calculator");
        check(requests[1].DeviceKeys.SequenceEqual([devices[0].Key, second.Key]) &&
            requests[1].Channels.All(c => c.ChannelIndex == 3 && c.Gain.R == .5f && c.ColorOrder == "GRB"),
            "Shared restore preserves all stable IDs, reported channel indices and calibration");
        check(ProfileJson.Serialize(profile with { Lighting = restored }) == json && !json.Contains("parameters") &&
            !json.Contains("expectedGeneration"), "Runtime union and session fields stay out of v1 JSON");
        var filtered = LightingProfile.RestoreScenes(restored, [devices[1]], key => key == devices[1].Key);
        check(filtered is [{ Effect: DeviceLighting }], "Restore filters excluded devices before checking availability");
        try
        {
            LightingProfile.RestoreScenes(restored, [.. inventory, devices[0]], _ => true);
            throw new Exception("Ambiguous identity accepted");
        }
        catch (ActionRequiredException) { check(true, "Ambiguous device identities fail before applying any scene"); }
    }

    private static async Task ProfileChecks(Action<bool, string> check, LightingDevice[] devices, LightingSettings unbound)
    {
        var directory = Directory.CreateTempSubdirectory("OiGame-profile-");
        try
        {
            var store = new ProfileStore(directory.FullName);
            var scene = new BasicLightingScene(devices, unbound with { RestoreOnLaunch = false }) { IsSpatial = true };
            scene.Arrange(0, true, 12, true);
            scene.Current.Effect = LightingPreset.Spatial.Single(p => p.Id == "Energy");
            scene.Current.Color = new(30, 60, 90);
            var spatial = scene.Request(false);
            var profile = new AppProfile { Lighting = LightingProfile.WithScene(unbound with { RestoreOnLaunch = false }, spatial) };
            check((await store.AutoSaveAsync(profile)).Success, "First submitted scene creates a profile automatically");
            var fresh = (await new ProfileStore(directory.FullName).LoadAsync()).Profile!;
            check(fresh.Lighting is { RestoreOnLaunch: true, Devices.Count: 2, SpaceEffect.Type: "Energy", EasyEffect.Speed: 0 },
                "New session loads all device bindings and keeps inactive imported settings");
            var latest = devices[0] with { Generation = 17 };
            var request = LightingProfile.Restore(fresh.Lighting, fresh.Lighting.Devices[0], latest);
            LightingValidation.Validate(request, [latest]);
            check(request.ExpectedGeneration == 17 && request.Effect.Equals(spatial.Effect) &&
                request.Channels[0].Points.SequenceEqual(spatial.Channels[0].Points),
                "Spatial restoration uses current generation and saved coordinates even with legacy global speed zero");

            scene.Selected.Remove(devices[1].Key);
            scene.IsSpatial = false;
            scene.Current.Brightness = 0;
            scene.Current.Effect = LightingPreset.Global.Single(p => p.Id == "StatusDisplay");
            var global = scene.Request(false).WithTemperature(new("gpu|temperature", 31, 83),
                new("gpu|temperature", 54, DateTimeOffset.UtcNow));
            var changed = LightingProfile.WithScene(fresh.Lighting with { RestoreOnLaunch = false }, global);
            check(!changed.RestoreOnLaunch && changed.Devices[0] == fresh.Lighting.Devices[1] &&
                changed.TemperatureEffect is { SourceDeviceKey: "gpu|temperature", MinimumCelsius: 31, MaximumCelsius: 83 },
                "Updating selected devices preserves excluded scenes, explicit opt-out and temperature binding");
            check((await store.AutoSaveAsync(fresh with { Lighting = changed })).Success &&
                (await new ProfileStore(directory.FullName).LoadAsync()).Profile!.Lighting.EasyEffect.Brightness == 0,
                "Automatic round trip preserves explicitly selected zero brightness");

            var perDevice = global with { Effect = new DeviceLighting(new()
                { Effect = EasyEffect.Breath, Color = new(55, 66, 77), Fps = 24 }) };
            var independent = LightingProfile.WithScene(changed with { SpaceEffect = new() { Speed = 0 } }, perDevice);
            var restored = LightingProfile.Restore(independent, independent.Devices.Single(d => d.Mode == "DeviceCalc"), latest);
            LightingValidation.Validate(restored, [latest]);
            check(restored.Mode == CalculationMode.DeviceCalc && restored.Effect.Equals(perDevice.Effect),
                "Advanced per-device parameters are independent of inactive spatial presets");
        }
        finally { directory.Delete(true); }
    }

    private static async Task TabChecks(Action<bool, string> check, LightingDevice[] devices, LightingSettings settings)
    {
        var scene = new BasicLightingScene(devices, settings);
        check(scene.AppliedPreset == null && scene.EditingPreset == null && !scene.ShouldSyncSelection,
            "Saved settings and device selection alone do not activate a preset");
        var queue = new EditQueue();
        var results = new List<LightingRequest>();
        void Schedule()
        {
            var request = scene.BeginEdit()!;
            queue.Schedule(() => { results.Add(request); scene.Complete(request, true); return Task.CompletedTask; });
        }
        Schedule();
        scene.Current.Brightness = .8;
        Schedule();
        check(scene.AppliedPreset == null && scene.EditingPreset?.Id == "Rainbow", "Pending selection is distinct from a submitted preset");
        scene.IsSpatial = true;
        check(scene.EditingPreset == null && !scene.ShouldSyncSelection, "Pending global settings never select a spatial preset");
        await Task.Delay(100);
        check(results.Count == 0, "Ordinary edits wait for the debounce interval");
        await queue.Idle;
        var global = results.Single();
        check(global.Mode == CalculationMode.EasyCalc && global.Parameters.Brightness == .8f && scene.AppliedPreset == null,
            "Rapid edits followed by a tab change submit only the original tab's latest snapshot");
        scene.IsSpatial = false;
        check(scene.AppliedPreset?.Id == "Rainbow" && scene.Pending == null, "Returning to the active tab restores the highlight without a request");
        scene.IsSpatial = true;
        scene.Complete(scene.BeginEdit()!, false);
        check(scene.AppliedPreset == null && scene.EditingPreset == null, "Failed spatial submission leaves the tab unselected");
        scene.IsSpatial = false;
        check(scene.AppliedPreset?.Id == "Rainbow", "Rejected effect leaves the last submitted tab active");
        scene.IsSpatial = true;
        scene.Current.Effect = LightingPreset.Spatial.Single(p => p.Id == "Rainbow");
        var space = scene.BeginEdit()!;
        scene.Complete(space, true);
        check(scene.AppliedPreset?.Name == "无限彩虹", "Successful spatial edit selects its own preset");
        scene.IsSpatial = false;
        check(scene.AppliedPreset == null && !scene.ShouldSyncSelection, "Equal effect IDs in different modes do not share a highlight");
        scene.IsSpatial = true;
        scene.Current.Effect = LightingPreset.Spatial.Single(p => p.Id == "Aurora");
        scene.BeginEdit();
        scene.Complete(scene.BeginEdit(power: true)!, true);
        scene.IsSpatial = false;
        var resume = scene.BeginEdit(power: true)!;
        check(scene.LightsOff && resume.Effect is SpatialLighting { Parameters.Effect: SpaceEffect.Rainbow },
            "Power restore targets the last submitted effect even after interrupting a draft and switching tabs");
        scene.Complete(resume, true);
        check(scene.AppliedPreset == null && !scene.LightsOff, "Restoring another tab does not activate the visible tab");
        var reopened = new BasicLightingScene(devices, settings, lastSubmitted: space);
        check(reopened.IsSpatial && reopened.AppliedPreset?.Id == "Rainbow", "Reopening the editor reflects the current session");
        var refreshed = new BasicLightingScene(devices, settings, lastSubmitted: space with { ExpectedGeneration = 7 });
        check(refreshed.AppliedPreset == null, "A previous enumeration cannot select a preset");
        scene.Selected.Clear();
        check(scene.BeginEdit() == null && scene.AppliedPreset == null, "An empty selection cannot apply or highlight an effect");
    }

    private static void LightingPreferenceChecks(Action<bool, string> check)
    {
        var directory = Directory.CreateTempSubdirectory("OiGame-lighting-preferences-");
        try
        {
            var root = directory.FullName;
            var initial = LightingPreferences.Load(root);
            var all = Enum.GetValues<DeviceFamily>();
            check(!initial.GpuPerformanceMode, "First launch leaves GPU performance mode off");
            check(initial.LoadDramLighting && !initial.ConflictTipShown && initial.EnabledFamilies().SequenceEqual(all),
                "First launch includes DRAM and leaves the conflict tip pending");
            File.WriteAllText(Path.Combine(root, "lighting-preferences.json"), """{"ConflictTipShown":true}""");
            check(LightingPreferences.Load(root) is { LoadDramLighting: true, ConflictTipShown: true, GpuPerformanceMode: false },
                "Old preferences keep DRAM on and GPU performance mode off");
            var selection = new LightingSelection();
            var dram = new DeviceKey(DeviceFamily.DRAM, "DIMM");
            var gpu = new DeviceKey(DeviceFamily.GCard, "GPU");
            var available = new HashSet<DeviceKey> { dram, gpu };
            File.WriteAllText(Path.Combine(root, "lighting-selection.json"), """[{"Family":1,"DeviceId":"GPU"}]""");
            selection.Load(root);
            check(selection.Includes(gpu) && !selection.Includes(dram), "Existing numeric family and device ID load unchanged");
            selection.Save(root, available, available);
            (initial with { LoadDramLighting = false }).Save(root);
            var disabled = LightingPreferences.Load(root);
            check(!disabled.ConflictTipShown && disabled.EnabledFamilies().SequenceEqual(all.Where(f => f != DeviceFamily.DRAM)),
                "Disabling DRAM before the first visit persists and keeps all other SDK families");
            var required = NativeModuleSet.RequiredFiles(disabled.EnabledFamilies());
            var full = NativeModuleSet.RequiredFiles(initial.EnabledFamilies());
            check(full.Contains("iGameDRAM.dll") && !required.Contains("iGameDRAM.dll") &&
                required.SetEquals(full.Except(["iGameDRAM.dll"])), "Disabled sessions omit only the DRAM SDK module");
            (disabled with { ConflictTipShown = true, GpuPerformanceMode = true }).Save(root);
            var restarted = LightingPreferences.Load(root);
            check(restarted.GpuPerformanceMode, "GPU performance mode persists across restart");
            selection.Load(root);
            check(restarted.ConflictTipShown && !restarted.LoadDramLighting &&
                available.Where(key => restarted.Allows(key.Family) && selection.Includes(key)).SequenceEqual([gpu]),
                "Remembering the tip preserves the DRAM switch and filters mixed scenes before device lookup");
            (restarted with { LoadDramLighting = true }).Save(root);
            var enabled = LightingPreferences.Load(root);
            check(enabled.GpuPerformanceMode, "Changing DRAM lighting preserves GPU performance mode");
            (enabled with { GpuPerformanceMode = false }).Save(root);
            check(LightingPreferences.Load(root) is { GpuPerformanceMode: false, LoadDramLighting: true, ConflictTipShown: true },
                "Turning GPU performance mode off preserves other hardware preferences");
            check(enabled.ConflictTipShown && enabled.EnabledFamilies().SequenceEqual(all) && selection.Restore(available).SetEquals(available),
                "Re-enabling memory lights preserves both the device selection and the one-time notice");
        }
        finally { directory.Delete(true); }
    }

    private static void SelectionChecks(Action<bool, string> check, LightingDevice[] devices, LightingSettings settings)
    {
        var directory = Directory.CreateTempSubdirectory("OiGame-selection-");
        try
        {
            var memory = new DeviceKey(DeviceFamily.DRAM, devices[0].Key.DeviceId);
            var empty = new DeviceKey(DeviceFamily.MBoard, "empty");
            LightingDevice[] inventory = [.. devices, new(memory, "DIMM", [new(0, "top", 5, 10)], 8, true),
                new(empty, "Empty", [new(0, "unconfigured", 0, 10)], 8, true)];
            LightingSelection Load()
            {
                var result = new LightingSelection();
                result.Load(directory.FullName);
                return result;
            }
            var preference = Load();
            var scene = new BasicLightingScene(inventory, settings, preference);
            check(scene.Selected.SetEquals([devices[0].Key, devices[1].Key, memory]), "First visit selects only stable devices with usable channels");
            scene.Selected.Remove(memory);
            preference.Save(directory.FullName, scene.Available, scene.Selected);
            check(!Load().Includes(memory) && Load().Includes(devices[0].Key), "Profile restoration respects explicit device exclusions");
            var reordered = new BasicLightingScene(inventory.Reverse().ToArray(), settings, Load());
            check(reordered.Available.Contains(memory) && !reordered.Selected.Contains(memory) && reordered.Selected.Contains(devices[0].Key),
                "Selection survives restart and reordering by family and ID, unchecked devices remain available");
            check(reordered.Request(false).Channels.All(c => c.Device != memory) && !reordered.Request(true).DeviceKeys.Contains(memory),
                "Unselected DRAM is excluded from effect and power-off requests");
            var disconnected = new BasicLightingScene([devices[0]], settings, preference);
            disconnected.Selected.Clear();
            preference.Save(directory.FullName, disconnected.Available, disconnected.Selected);
            check(Load().Restore(scene.Available).SetEquals([devices[1].Key]), "Editing while a selected device is offline preserves its choice");
            preference.Save(directory.FullName, scene.Available, new HashSet<DeviceKey>());
            check(new BasicLightingScene(inventory, settings, Load()).Selected.Count == 0, "Explicitly selecting none is distinct from a missing preference");
            scene.Selected.Add(memory);
            preference.Save(directory.FullName, scene.Available, scene.Selected);
            check(Load().Restore(scene.Available).Contains(memory) && !File.Exists(Path.Combine(directory.FullName, "profile.json")),
                "Reselecting a device does not save the scene");
        }
        finally { directory.Delete(true); }
    }
}
