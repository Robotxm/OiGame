using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OiGame.Lighting;
using OiGame.Lighting.Interop;

if (args.Contains("--bench"))
{
    LightingBenchmarks.Run();
    return;
}

var passed = 0;
void Check(bool value, string name) { if (!value) throw new Exception("FAIL: " + name); passed++; Console.WriteLine("PASS " + name); }
void Reject(Action action, string name) { try { action(); } catch (ArgumentException) { Check(true, name); return; } throw new Exception("FAIL: did not reject " + name); }

ManagedChecks.Run(Check);
NativeLightingBackend.VerifyAbi();
await BasicLightingTests.Run(Check);
await DeviceStartupTests.Run(Check);
await UserFeedbackTests.Run(Check);
Check(typeof(LightingCoordinator).Assembly.GetType("OiGame.Lighting.SimulatedLightingBackend") == null, "Simulated backend is absent from the shipped lighting assembly");
Check(Marshal.SizeOf<iGameLEDDevice_Buffer>() == 15776 && Marshal.SizeOf<iGameLEDChannel>() == 968, "Device/channel marshalled layout");
Check(Marshal.SizeOf<iGameEasyCalc_LEDParameter>() == 32 && Marshal.SizeOf<iGameSpaceCalc_LEDParameter>() == 36 && Marshal.SizeOf<iGameEasyCalc_StateRealityData>() == 24, "Calculator layouts");
Check(Marshal.SizeOf<iGameSpaceCalc_RGBData>() == 30008 && Marshal.SizeOf<iGameEasyCalc_RGBList>() == 304 && Marshal.SizeOf<iGameTransfer_RGBData_ToApp>() == 30002 && Marshal.SizeOf<USBHIDDeviceBuffer>() == 140, "Frame/HID layouts");
Check(Marshal.OffsetOf<iGameLEDChannel>(nameof(iGameLEDChannel.RGB_Index_0)).ToInt32() == 144 && Marshal.OffsetOf<iGameLEDDevice_Buffer>(nameof(iGameLEDDevice_Buffer.Win11Support)).ToInt32() == 15772, "I1 versus BOOL padding");
var allocated = Allocate.DeviceBuffer();
Check(allocated.Channel.Length == 16 && allocated.Channel.All(c => c.Name.Length == 128 && c.Points.Length == 100), "Complete nested inline arrays");
var address = Marshal.AllocHGlobal(Marshal.SizeOf<iGameLEDDevice_Buffer>());
try
{
    allocated.DeviceIndex = 47; allocated.PMode = true; allocated.Channel[3].Enabled = true; allocated.Channel[3].Points[99] = new() { X = 98, Y = 42 };
    Marshal.StructureToPtr(allocated, address, false);
    var roundTrip = Marshal.PtrToStructure<iGameLEDDevice_Buffer>(address);
    Check(roundTrip.DeviceIndex == 47 && roundTrip.PMode && roundTrip.Channel[3].Enabled && roundTrip.Channel[3].Points[99].Y == 42, "Full buffer marshalled round-trip, no SDK load");
    Marshal.DestroyStructure<iGameLEDDevice_Buffer>(address);
}
finally { Marshal.FreeHGlobal(address); }

var original = Allocate.DeviceBuffer();
original.DeviceIndex = 47; original.BusIndex = 19; original.DeviceFlag = 999; original.ChannelCount = 2;
original.Channel[0].ChannelIndex = 7; original.Channel[0].Length = 10; original.Channel[0].MaxLength = 100;
original.Channel[1].ChannelIndex = 42; original.Channel[1].Length = 12; original.Channel[1].MaxLength = 100;
var rawKey = new DeviceKey(DeviceFamily.GCard, "RAW");
var edited = NativeLightingBackend.PrepareBuffer(original, new LightingRequest { DeviceKeys = [rawKey], Effect = new DeviceLighting(new()), Channels = [new() { Device = rawKey, ChannelIndex = 42, Length = 12, Gain = new(.25f, .5f, 1), ColorOrder = "BGR" }] }, rawKey);
Check(edited.DeviceIndex == 47 && edited.BusIndex == 19 && edited.DeviceFlag == 999 && edited.Channel[1].ChannelIndex == 42, "Native identity fields survive configuration");
Check(edited.LEDCalcMode == iGameLEDCalcMode.DeviceCalc && edited.Channel[1].Calibration.G == .5f && edited.Channel[1].RGB_Index_0 == RGB_Index.B && edited.Channel[0].Calibration.R == 1, "Calibration/order respect reported index and preserve DeviceCalc");
Check(original.Channel[1].Calibration.G == 0 && !ReferenceEquals(original.Channel, edited.Channel) && !ReferenceEquals(original.Channel[1].Points, edited.Channel[1].Points), "Configuration deep-copy does not mutate retained native buffer");
var spaceEdited = NativeLightingBackend.PrepareBuffer(original, new LightingRequest { DeviceKeys = [rawKey], Effect = new SpatialLighting(new()), Channels = [new() { Device = rawKey, ChannelIndex = 42, Length = 2, Points = [new(2, 3), new(4, 5)] }] }, rawKey);
Check(!spaceEdited.Channel[0].Enabled && spaceEdited.Channel[1].Enabled && spaceEdited.Channel[1].Points.Length == 100 && spaceEdited.Channel[1].Points[1].Y == 5 && spaceEdited.Channel[1].Points[99].X == 0, "Space excludes unmapped channel and fully initializes fixed capacity");

var gpu = new DeviceKey(DeviceFamily.GCard, "A"); var usb = new DeviceKey(DeviceFamily.USBLED, "B");
var example = SpaceLayout.Build([new(gpu, 2, SegmentDirection.Horizontal, 10, 20, 3), new(usb, 12, SegmentDirection.Vertical, 14, 21, 2)]);
Check(example.Width == 20 && example.Height == 11 && example.Channels[0].Points.SequenceEqual(new[] { new LedPoint(0, 3), new LedPoint(1, 3), new LedPoint(2, 3) }) && example.Channels[1].Points.SequenceEqual(new[] { new LedPoint(4, 0), new LedPoint(4, 1) }), "Document spatial golden example");
var multi = SpaceLayout.Build([new(gpu, 2, SegmentDirection.Horizontal, 10, 20, 2), new(gpu, 2, SegmentDirection.Horizontal, 15, 20, 2)]);
Check(multi.Channels[0].Length == 4 && multi.Channels[0].Points[2].X == 5, "Multiple segments accumulate instead of overwriting");
Reject(() => SpaceLayout.Build([new(gpu, 2, SegmentDirection.Horizontal, -.1, 20)]), "Negative fractional coordinate");
Reject(() => SpaceLayout.Build([new(gpu, 2, SegmentDirection.Horizontal, 99, 20, 2)]), "Native coordinate 100 forbidden");
Reject(() => SpaceLayout.Build([new(gpu, 2, SegmentDirection.Horizontal, 0, 0)]), "Flipped edge 100 forbidden");
Check(new DeviceKey(DeviceFamily.GCard, "ABC1") != new DeviceKey(DeviceFamily.GCard, "ABC"), "Structured device identity");

var simulated = new SimulatedLightingBackend();
await using (var host = new LightingCoordinator(simulated))
{
    var devices = await host.InitializeAsync();
    Check(devices.Count == 6 && devices.Any(d => d.Key.Family == DeviceFamily.USBLED) && devices.All(d => d.IsSimulated), "Six explicit synthetic families including USB");
    var request = new LightingRequest { DeviceKeys = devices.Select(d => d.Key).ToArray() };
    Check(await host.ApplyAsync(request) is LightingApplyResult.Simulated { State: ApplyState.Simulated, WasSubmitted: true },
        "Simulation never claims physical success");
    var beforeInvalid = simulated.CallLog.Count;
    Check(await host.ApplyAsync(request with { Effect = default }) is LightingApplyResult.Rejected { WasSubmitted: false },
        "Default union without a case is rejected");
    var unbound = request with { Effect = new GlobalLighting(new() { Effect = EasyEffect.StatusDisplay }) };
    Check(await host.ApplyAsync(unbound) is LightingApplyResult.Rejected { Issue: LightingIssue.TemperatureSource },
        "A temperature draft needs a complete source before submission");
    var sample = new TemperatureInput("gpu", 20, DateTimeOffset.UtcNow);
    Reject(() => request.WithTemperature(new("gpu"), sample), "Ordinary lighting cannot bind temperature");
    var unrelated = request with { Effect = new GlobalLighting(new(), new(new("gpu"), sample)) };
    Check(await host.ApplyAsync(unrelated) is LightingApplyResult.Rejected { Issue: LightingIssue.TemperatureSource } &&
        host.ActiveTemperature == null && simulated.CallLog.Count == beforeInvalid, "Rejected cases never reach the backend");
    Check(simulated.CallLog.Count(x => x.Contains(".Set_FPS")) == 6 && simulated.CallLog.All(x => !x.Contains("Get_FPS")), "All six FPS requests use setter");
    var channel = new ChannelConfiguration { Device = devices[0].Key, ChannelIndex = 0, Length = 20 };
    Reject(() => LightingValidation.Validate(request with { Channels = [channel with { Gain = new(float.NaN, 1, 1) }] }, devices), "Nonfinite gain rejected");
    Reject(() => LightingValidation.Validate(request with { Channels = [channel with { Gain = new(.24f, 1, 1) }] }, devices), "Out of range gain rejected");
    Reject(() => LightingValidation.Validate(request with { Channels = [channel with { ColorOrder = "RRG" }] }, devices), "Color order must be a permutation");
    Reject(() => LightingValidation.Validate(request with { Channels = [channel with { Length = 101 }] }, devices), "Channel capacity enforced");
    Reject(() => LightingValidation.Validate(request with { Channels = [channel, channel] }, devices), "Duplicate channel rejected");
    Reject(() => LightingValidation.Validate(request with { Effect = new DeviceLighting(new() { Effect = EasyEffect.Music }) }, devices), "Device mode effect capability enforced");
    Reject(() => LightingValidation.Validate(request with { Effect = new GlobalLighting(new() { Effect = EasyEffect.ImmersiveGameplay }) }, devices), "Unavailable immersive input rejected");
    var chroma = new OiGame.App.BasicLightingScene(devices, new() { EasyEffect = new() { Type = "RazerConnect", Brightness = .65 } });
    var sync = chroma.Request(false);
    Check(chroma.Current.Effect is { Speed: false, Music: false, Color: false, Direction: false } &&
        sync.Effect is GlobalLighting { Parameters: { Effect: EasyEffect.RazerConnect, Brightness: .65f } p } && (int)p.Effect == (int)iGameEasyCalc_LEDType.RazerConnect,
        "Razer Connect restores the Chroma preset with brightness and the native effect ID");
    Check((await host.ApplyAsync(sync)).WasSubmitted && simulated.LastRequest is { Effect: GlobalLighting { Parameters.Effect: EasyEffect.RazerConnect } },
        "Global synchronization forwards Chroma to EasyCalc");
    Check(host.LastSubmitted is { Effect: GlobalLighting { Parameters.Effect: EasyEffect.RazerConnect } }, "Coordinator exposes the session's last successful submission");
    Reject(() => LightingValidation.Validate(sync with { Effect = new DeviceLighting((EasyEffectParameters)sync.Parameters) }, devices), "Razer Connect is not a single-device effect");
    Check((await host.ApplyAsync(request with { Effect = new SpatialLighting(new()), Channels = [] })).State == ApplyState.Rejected, "Unconfigured space mode rejected before writes");

    var sensor = new TemperatureInput("gpu/second/temperature", 0, DateTimeOffset.UtcNow);
    var temp = request with { DeviceKeys = [devices[0].Key], Effect = new GlobalLighting(new() { Effect = EasyEffect.StatusDisplay }, new(new(sensor.SensorKey), sensor)) };
    Check((await host.ApplyAsync(temp)).WasSubmitted && simulated.LastTemperature!.Celsius == 0, "Valid 0 Celsius is not missing");
    Check((await host.ApplyAsync(request with { DeviceKeys = [devices[1].Key], Effect = new DeviceLighting(new()) })).WasSubmitted && (await host.UpdateTemperatureAsync(sensor with { Celsius = 50 })).WasSubmitted, "Unrelated per-device edit preserves active temperature source");
    Check((await host.UpdateTemperatureAsync(sensor with { SensorKey = "gpu/first/temperature" })).State == ApplyState.Rejected, "Exact sensor identity required");
    Check((await host.UpdateTemperatureAsync(sensor with { CapturedAt = DateTimeOffset.UtcNow.AddSeconds(-20) })).State == ApplyState.Rejected, "Stale temperature rejected; last valid value retained");
    var customBinding = new TemperatureBinding(sensor.SensorKey) { SleepOnStale = true, LowColor = new(1, 2, 3), NormalColor = new(4, 5, 6), HighColor = new(7, 8, 9) };
    await host.ApplyAsync(temp.WithTemperature(customBinding, sensor));
    Check(simulated.LastTemperatureBinding == customBinding, "Configured temperature colors forwarded");
    Check((await host.UpdateTemperatureAsync(sensor with { IsValid = false })).WasSubmitted && simulated.LastRequest is { Effect: GlobalLighting { Parameters.Effect: EasyEffect.Sleep, Temperature: null } }, "Invalid sample activates configured Sleep fallback");
    var callCount = simulated.CallLog.Count;
    await host.UpdateTemperatureAsync(sensor with { IsValid = false });
    Check(simulated.CallLog.Count == callCount, "Repeated stale samples do not reapply Sleep");
    Check((await host.UpdateTemperatureAsync(sensor with { Celsius = 60 })).WasSubmitted && simulated.LastRequest is { UsesTemperature: true } && simulated.LastTemperature!.Celsius == 60, "Fresh sample restores prior temperature effect");
    await host.ApplyAsync(request with { DeviceKeys = [devices[0].Key], Effect = new DeviceLighting(new()) });
    Check((await host.UpdateTemperatureAsync(sensor)).State == ApplyState.Rejected, "Last status target removed stops temperature forwarding");

    var keyboard = devices.Single(d => d.Key.Family == DeviceFamily.KeyBoard);
    var pair = temp.WithTemperature(customBinding, sensor) with
    {
        DeviceKeys = [devices[0].Key, keyboard.Key],
        Channels = [channel, channel with { Device = keyboard.Key }]
    };
    await host.ApplyAsync(pair);
    Check(host.ActiveTemperature == customBinding, "Only a submitted scene activates temperature forwarding");
    Check(await host.SetOwnershipAsync(keyboard.Key, DeviceOwnership.Via) is LightingApplyResult.Simulated,
        "Simulated ownership transfer reports the simulated outcome");
    await host.UpdateTemperatureAsync(sensor with { IsValid = false });
    Check(simulated.LastRequest is { DeviceKeys: [var remaining], Channels: [var kept], Temperature: null } &&
        remaining == devices[0].Key && kept.Device == remaining, "Sleep fallback excludes the transferred device and its channels");
    await host.UpdateTemperatureAsync(sensor with { Celsius = 67 });
    Check(simulated.LastRequest is { DeviceKeys: [var resumed], Temperature.Initial.Celsius: 67 } &&
        resumed == devices[0].Key, "Fresh temperature restores only the remaining target with a new sample");
    await host.SetOwnershipAsync(devices[0].Key, DeviceOwnership.Application);
    Check(host.ActiveTemperature == null && await host.UpdateTemperatureAsync(sensor) is LightingApplyResult.Rejected,
        "Releasing the last temperature target stops updates even during ownership changes");
    Check((await host.ApplyAsync(request with { DeviceKeys = [keyboard.Key] })).State == ApplyState.Rejected, "VIA ownership prevents implicit takeover");
    await host.SetOwnershipAsync(keyboard.Key, DeviceOwnership.Application);
    Check((await host.ApplyAsync(request with { DeviceKeys = [keyboard.Key] })).WasSubmitted, "Explicit application takeover allows scene");
    var oldGeneration = devices[0].Generation;
    await host.RefreshAsync();
    Check(host.LastSubmitted == null, "Refreshing the device inventory clears submitted state");
    Check((await host.ApplyAsync(request with { ExpectedGeneration = oldGeneration })).State == ApplyState.Rejected, "Old enumeration generation cannot write");
    await host.SuspendAsync();
    Check((await host.ApplyAsync(request)).State == ApplyState.Rejected, "Suspended host rejects commands");
    await host.InitializeAsync();
    Check((await host.ApplyAsync(request)).WasSubmitted, "Resume creates usable new inventory");
}
Check(simulated.CallLog.Last() == "Dispose", "Backend released after queued work");

// This recording double exercises physical-submission results without loading any hardware driver.
var output = new RecordingBackend { IsSimulated = false };
await using (var host = new LightingCoordinator(output))
{
    var device = (await host.InitializeAsync()).Single();
    var valid = new LightingRequest { DeviceKeys = [device.Key] };
    LightingApplyResult? observed = null;
    host.Applied += (_, result) => observed = result;
    var accepted = await host.ApplyAsync(valid);
    Check(accepted is LightingApplyResult.SubmittedUnverified { WasSubmitted: true, State: ApplyState.SubmittedUnverified } &&
        ReferenceEquals(observed, accepted), "Submission and event agree without claiming readback");
    var previous = host.LastSubmitted;
    Check(await host.ApplyAsync(valid with { ExpectedGeneration = -1 }) is LightingApplyResult.Rejected { Issue: LightingIssue.DeviceUnavailable } &&
        ReferenceEquals(previous, host.LastSubmitted), "Rejection leaves the previous submitted scene intact");
    output.FailApply = true;
    var failed = await host.ApplyAsync(valid);
    Check(failed is LightingApplyResult.Failed { WasSubmitted: false, State: ApplyState.Failed } &&
        ReferenceEquals(observed, failed) && host.LastSubmitted == null && host.ActiveTemperature == null,
        "An output failure clears uncertain session state and is distinct from preflight rejection");
}
var recording = new RecordingBackend();
var serial = new LightingCoordinator(recording);
var serialDevices = await serial.InitializeAsync();
await serial.InitializeAsync();
await serial.RefreshAsync();
await serial.RefreshAsync(queryIdentity: false);
await serial.SuspendAsync();
await serial.InitializeAsync();
Check(recording.DiscoveryModes.SequenceEqual([true, true, false, true]),
    "Startup, refresh and resume query identity, an explicit passive refresh does not persist or trigger a second startup");
await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => serial.ApplyAsync(new() { DeviceKeys = [serialDevices[0].Key] })));
await serial.DisposeAsync();
Check(recording.Threads.Distinct().Count() == 1 && recording.MaximumConcurrent == 1, "Init/apply/dispose remain serial on one fixed thread");
Check(recording.Calls.Last() == "Dispose", "Shutdown drains pending calls");
try { await serial.InitializeAsync(); throw new Exception("Disposed coordinator accepted work"); } catch (ObjectDisposedException) { Check(true, "Disposed coordinator rejects new work"); }
using (var native = new NativeLightingBackend(new("does-not-exist")))
{
    try { native.Initialize(1); throw new Exception("Native startup was not gated"); }
    catch (InvalidOperationException) { Check(true, "Native disabled before path/module/hardware access"); }
}
Console.WriteLine($"{passed} lighting checks passed. " + (args.Contains("--chroma-probe")
    ? "Live Chroma input, simulated lighting outputs." : "No hardware output."));

sealed class RecordingBackend : ILightingBackend
{
    public bool IsSimulated { get; init; } = true;
    public bool FailApply { get; set; }
    public ConcurrentQueue<int> Threads { get; } = new();
    public ConcurrentQueue<string> Calls { get; } = new();
    public List<bool> DiscoveryModes { get; } = [];
    public IReadOnlyList<LightingDevice> Initialize(long generation, bool queryIdentity)
    {
        DiscoveryModes.Add(queryIdentity);
        return Initialize(generation);
    }
    private int concurrent;
    public int MaximumConcurrent { get; private set; }
    private void Record(string call) { Threads.Enqueue(Environment.CurrentManagedThreadId); Calls.Enqueue(call); MaximumConcurrent = Math.Max(MaximumConcurrent, Interlocked.Increment(ref concurrent)); Thread.Sleep(1); Interlocked.Decrement(ref concurrent); }
    public IReadOnlyList<LightingDevice> Initialize(long generation) { Record("Initialize"); return [new(new(DeviceFamily.GCard, "test"), "test", [new(7, "non-contiguous channel", 10, 10)], generation, true)]; }
    public void Apply(LightingRequest request)
    {
        Record("Apply");
        if (FailApply) throw new IOException("Simulated output error");
    }
    public void SetTemperature(TemperatureInput input, TemperatureBinding binding) => Record("Temperature");
    public void SetOwnership(DeviceKey device, DeviceOwnership ownership) => Record("Ownership");
    public void Stop() => Record("Stop");
    public void Dispose() => Record("Dispose");
}
