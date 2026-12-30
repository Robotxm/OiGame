using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using OiGame.Lighting.Interop;

namespace OiGame.Lighting;

public sealed record NativeLightingOptions(string SdkRoot, bool EnableHardware = false, bool AcknowledgeUnverifiedAbi = false)
{
    public IReadOnlyList<DeviceFamily> EnabledFamilies { get; init; } = Enum.GetValues<DeviceFamily>();
}

/// <summary>Opt-in adapter for the exact 2026-11-08 analyzed binaries. Hardware behavior is unverified.</summary>
public sealed class NativeLightingBackend : ILightingBackend
{
    private readonly NativeLightingOptions options;
    private NativeModuleSet? modules;
    private readonly Dictionary<DeviceFamily, FamilyApi> families = [];
    private readonly Dictionary<DeviceKey, iGameLEDDevice_Buffer> buffers = [];
    private readonly Dictionary<DeviceKey, EasyEffectParameters> perDeviceEffects = [];
    private readonly Dictionary<DeviceKey, CalculationMode> ownedModes = [];
    private VoidCall? easyStop, spaceStop, easyUninit, spaceUninit, transferUninit, transferEasy, transferSpace;
    private EasyCall? calcEasy;
    private SpaceCall? calcSpace;
    private StateCall? setState;
    private bool ready;
    private int ownerThread;
    private Mutex? instanceMutex;
    private IReadOnlyList<LightingDevice> inventory = [];
    public bool IsSimulated => false;
    public NativeLightingBackend(NativeLightingOptions options) => this.options = options;

    public IReadOnlyList<LightingDevice> Initialize(long generation)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess) throw new PlatformNotSupportedException("硬件灯效只支持 Windows x64。");
        if (!options.EnableHardware || !options.AcknowledgeUnverifiedAbi) throw new InvalidOperationException("原生灯效需显式启用，并确认此 ABI 尚未完成设备验收。");
        if (ready) return inventory;
        if (ownerThread != 0 && ownerThread != Environment.CurrentManagedThreadId) throw new InvalidOperationException("SDK 生命周期必须在同一工作线程执行。");
        ownerThread = Environment.CurrentManagedThreadId;
        if (options.EnabledFamilies.Count == 0 || options.EnabledFamilies.Distinct().Count() != options.EnabledFamilies.Count || options.EnabledFamilies.Any(f => !Enum.IsDefined(f))) throw new ArgumentException("启用设备族无效。");
        foreach (var name in new[] { "iGameCenter", "iGameCenter.Service" })
        {
            var processes = Process.GetProcessesByName(name);
            try { if (processes.Length != 0) throw new LightingBusyException(name); }
            finally { foreach (var process in processes) process.Dispose(); }
        }
        instanceMutex = new Mutex(false, "Local\\OiGame.NativeLighting.SingleOwner");
        bool locked;
        try { locked = instanceMutex.WaitOne(0); } catch (AbandonedMutexException) { locked = true; }
        if (!locked) { instanceMutex.Dispose(); instanceMutex = null; throw new LightingBusyException("OiGame"); }
        try
        {
            VerifyAbi();
            modules = new NativeModuleSet(options.SdkRoot, options.EnabledFamilies);
            // Resolve every required export before the first initialization call.
            var initSpace = modules.Get<VoidCall>("iGameSpaceCalc", "Init");
            var initEasy = modules.Get<VoidCall>("iGameEasyCalc", "Init");
            var initTransfer = modules.Get<VoidCall>("iGameTransfer", "Init");
            var resolvedSpaceStop = modules.Get<VoidCall>("iGameSpaceCalc", "Stop");
            var resolvedEasyStop = modules.Get<VoidCall>("iGameEasyCalc", "Stop");
            var resolvedSpaceUninit = modules.Get<VoidCall>("iGameSpaceCalc", "UnInit");
            var resolvedEasyUninit = modules.Get<VoidCall>("iGameEasyCalc", "UnInit");
            var resolvedTransferUninit = modules.Get<VoidCall>("iGameTransfer", "UnInit");
            transferEasy = modules.Get<VoidCall>("iGameTransfer", "Set_EasyCalc");
            transferSpace = modules.Get<VoidCall>("iGameTransfer", "Set_SpaceCalc");
            calcEasy = modules.Get<EasyCall>("iGameEasyCalc", "Calc_Effects");
            calcSpace = modules.Get<SpaceCall>("iGameSpaceCalc", "Calc_Effects");
            setState = modules.Get<StateCall>("iGameEasyCalc", "Set_StateReality");
            foreach (var family in options.EnabledFamilies) families.Add(family, new FamilyApi(modules, family));
            initSpace(); spaceStop = resolvedSpaceStop; spaceUninit = resolvedSpaceUninit;
            initEasy(); easyStop = resolvedEasyStop; easyUninit = resolvedEasyUninit;
            var found = new List<(LightingDevice Device, iGameLEDDevice_Buffer Buffer)>();
            foreach (var family in options.EnabledFamilies.OrderBy(FamilyOrder))
            {
                var api = families[family];
                api.Initialize();
                var count = api.Count();
                if (count is < 0 or > 256) throw new InvalidDataException($"{family} 返回无效设备数量 {count}。");
                for (var slot = 0; slot < count; slot++)
                {
                    var buffer = Allocate.DeviceBuffer();
                    api.GetInfo(slot, ref buffer);
                    ValidateBuffer(buffer, family);
                    var key = new DeviceKey(family, Decode(buffer.DeviceID));
                    var channels = Array.AsReadOnly(buffer.Channel.Take(buffer.ChannelCount).Select(c => new LightingChannel(c.ChannelIndex, Decode(c.Name), c.Length, c.MaxLength)).ToArray());
                    found.Add((new LightingDevice(key, Decode(buffer.Name), channels, generation, false, family == DeviceFamily.MBoard && buffer.Win11Support, !string.IsNullOrWhiteSpace(key.DeviceId)), buffer));
                }
            }
            initTransfer(); transferUninit = resolvedTransferUninit;
            var duplicateKeys = found.GroupBy(x => x.Device.Key).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
            inventory = Array.AsReadOnly(found.Select(x => x.Device with { HasStableIdentity = x.Device.HasStableIdentity && !duplicateKeys.Contains(x.Device.Key) }).ToArray());
            foreach (var entry in found.Where(x => x.Device.HasStableIdentity && !duplicateKeys.Contains(x.Device.Key)))
            {
                buffers.Add(entry.Device.Key, entry.Buffer);
                perDeviceEffects.Add(entry.Device.Key, new());
            }
            ready = true;
            return inventory;
        }
        catch { Stop(); throw; }
    }
    public void Apply(LightingRequest request)
    {
        EnsureReady();
        LightingValidation.Validate(request, inventory);
        // EasyCalc registers its Chroma Broadcast callback when the module loads.
        // Check it before detaching devices or changing the active calculator.
        if (request.Effect is GlobalLighting { Parameters.Effect: EasyEffect.RazerConnect } &&
            !modules!.Get<CanRazerConnectCall>("iGameEasyCalc", "CanRazerConnect")())
            throw new LightingInputException(LightingIssue.Chroma, "雷蛇 Chroma 未连接。请启动雷蛇软件并开启 Chroma 同步，然后重新查找设备。");
        // All DTO validation completes before changing a calculator or device.
        var updated = request.DeviceKeys.ToDictionary(k => k, k => PrepareBuffer(buffers[k], request, k));
        // A calculator has one shared parameter block. Detach previous participants omitted
        // from the new selection before changing it, restoring their saved DeviceCalc effect.
        if (request.Mode is CalculationMode.EasyCalc or CalculationMode.SpaceCalc)
            foreach (var key in ownedModes.Where(p => p.Value == request.Mode && !request.DeviceKeys.Contains(p.Key)).Select(p => p.Key).ToArray())
            {
                var previous = buffers[key];
                previous.LEDCalcMode = iGameLEDCalcMode.DeviceCalc;
                families[key.Family].SetDevice(previous, ToNative(perDeviceEffects[key]));
                buffers[key] = previous;
                ownedModes[key] = CalculationMode.DeviceCalc;
            }
        if (request.Temperature is { } temperature) SetTemperature(temperature.Initial, temperature.Binding);
        foreach (var family in request.DeviceKeys.Select(k => k.Family).Distinct()) families[family].SetFps(request.Parameters.Fps);
        var enteringSpace = EnteringSpace(request, ownedModes);
        if (enteringSpace.Length != 0)
        {
            // Sleep is needed on entry. Repeating it for every slider update blanks the LEDs.
            var sleep = ToNative(new EasyEffectParameters { Effect = EasyEffect.Sleep, Fps = request.Parameters.Fps });
            foreach (var key in enteringSpace) families[key.Family].SetDevice(updated[key], sleep);
            Thread.Sleep(100);
        }
        foreach (var (key, buffer) in updated)
        {
            var api = families[key.Family];
            switch (request.Effect)
            {
                case DeviceLighting device: api.SetDevice(buffer, ToNative(device.Parameters)); perDeviceEffects[key] = device.Parameters; break;
                case GlobalLighting: api.SetEasy(buffer); break;
                case SpatialLighting: api.SetSpace(buffer); break;
            }
            buffers[key] = buffer;
            ownedModes[key] = request.Mode;
        }
        if (request.Effect is GlobalLighting global) { transferEasy!(); calcEasy!(ToNative(global.Parameters)); }
        if (request.Effect is SpatialLighting spatial) { transferSpace!(); calcSpace!(ToNative(spatial.Parameters)); }
    }
    internal static DeviceKey[] EnteringSpace(LightingRequest request, IReadOnlyDictionary<DeviceKey, CalculationMode> modes) =>
        request.Mode == CalculationMode.SpaceCalc
            ? request.DeviceKeys.Where(key => modes.GetValueOrDefault(key) != CalculationMode.SpaceCalc).ToArray()
            : [];

    public void SetTemperature(TemperatureInput input, TemperatureBinding binding)
    {
        EnsureReady();
        LightingValidation.ValidateTemperature(input, binding, DateTimeOffset.UtcNow);
        setState!(new() { temperature_Reality = checked((int)Math.Round(input.Celsius)), temperature_Min = binding.Minimum, temperature_Max = binding.Maximum,
            Color_Min = new() { R = binding.LowColor.R, G = binding.LowColor.G, B = binding.LowColor.B },
            Color_Normal = new() { R = binding.NormalColor.R, G = binding.NormalColor.G, B = binding.NormalColor.B },
            Color_Max = new() { R = binding.HighColor.R, G = binding.HighColor.G, B = binding.HighColor.B } });
    }
    public void SetOwnership(DeviceKey device, DeviceOwnership ownership)
    {
        EnsureReady();
        if (!buffers.TryGetValue(device, out var buffer)) throw new ArgumentException("设备不存在或 ID 不唯一。");
        switch (ownership)
        {
            case DeviceOwnership.Application:
                buffer.LEDCalcMode = iGameLEDCalcMode.DeviceCalc;
                families[device.Family].SetDevice(buffer, ToNative(new EasyEffectParameters { Effect = EasyEffect.Sleep }));
                break;
            case DeviceOwnership.WindowsDynamicLighting when device.Family == DeviceFamily.MBoard && buffer.Win11Support:
                modules!.Get<DeviceCall>("iGameMBoard", "Set_Win11Mode")(buffer); buffer.LEDCalcMode = iGameLEDCalcMode.Win11Mode; break;
            case DeviceOwnership.Via when device.Family == DeviceFamily.KeyBoard:
                if (!modules!.Get<DeviceBoolCall>("iGameKeyBoard", "Set_VIA")(buffer)) throw new InvalidOperationException("SDK 拒绝 VIA 请求。"); buffer.LEDCalcMode = iGameLEDCalcMode.None; break;
            case DeviceOwnership.ExternalControlBox when device.Family == DeviceFamily.ControlBox:
                modules!.Get<CommandCall>("iGameControlBox", "Set_CMD")(buffer, 240); buffer.LEDCalcMode = iGameLEDCalcMode.None; break;
            default: throw new ArgumentException("设备不支持此所有权模式。");
        }
        buffers[device] = buffer;
        ownedModes.Remove(device);
    }
    internal static iGameLEDDevice_Buffer PrepareBuffer(iGameLEDDevice_Buffer original, LightingRequest request, DeviceKey key)
    {
        var buffer = original;
        buffer.Channel = original.Channel.Select(c => { c.Name = c.Name.ToArray(); c.Points = c.Points.ToArray(); return c; }).ToArray();
        buffer.LEDCalcMode = (iGameLEDCalcMode)request.Mode;
        if (key.Family == DeviceFamily.GCard) buffer.PMode = request.GpuPerformanceMode;
        for (var i = 0; i < buffer.ChannelCount; i++)
        {
            ref var channel = ref buffer.Channel[i];
            var reportedIndex = channel.ChannelIndex;
            var settings = request.Channels.SingleOrDefault(c => c.Device == key && c.ChannelIndex == reportedIndex);
            if (!float.IsFinite(channel.Calibration.R) || channel.Calibration.R < .25f || channel.Calibration.R > 1) channel.Calibration.R = 1;
            if (!float.IsFinite(channel.Calibration.G) || channel.Calibration.G < .25f || channel.Calibration.G > 1) channel.Calibration.G = 1;
            if (!float.IsFinite(channel.Calibration.B) || channel.Calibration.B < .25f || channel.Calibration.B > 1) channel.Calibration.B = 1;
            channel.Enabled = request.Mode != CalculationMode.SpaceCalc && channel.Length > 0;
            if (settings is null) continue;
            channel.Enabled = settings.Enabled;
            channel.Length = settings.Length;
            channel.Calibration = new() { R = settings.Gain.R, G = settings.Gain.G, B = settings.Gain.B };
            channel.RGB_Index_0 = (RGB_Index)"RGB".IndexOf(settings.ColorOrder[0]);
            channel.RGB_Index_1 = (RGB_Index)"RGB".IndexOf(settings.ColorOrder[1]);
            channel.RGB_Index_2 = (RGB_Index)"RGB".IndexOf(settings.ColorOrder[2]);
            if (request.Mode == CalculationMode.SpaceCalc)
            {
                channel.Points = new iGame_Point[100];
                for (var p = 0; p < settings.Points.Count; p++) channel.Points[p] = new() { X = settings.Points[p].X, Y = settings.Points[p].Y };
            }
        }
        return buffer;
    }
    private void EnsureReady() { if (!ready) throw new InvalidOperationException("SDK 尚未就绪。"); if (Environment.CurrentManagedThreadId != ownerThread) throw new InvalidOperationException("SDK 调用必须在生命周期工作线程执行。"); }
    public void Stop()
    {
        if (ownerThread != 0 && Environment.CurrentManagedThreadId != ownerThread) throw new InvalidOperationException("SDK 释放必须在生命周期工作线程执行。");
        ready = false;
        var errors = new List<Exception>();
        void Cleanup(Action action) { try { action(); } catch (Exception ex) { errors.Add(ex); } }
        if (easyStop != null) Cleanup(() => easyStop());
        if (spaceStop != null) Cleanup(() => spaceStop());
        if (transferUninit != null) Cleanup(() => transferUninit());
        foreach (var api in families.OrderByDescending(p => FamilyOrder(p.Key)).Select(p => p.Value)) Cleanup(api.Stop);
        if (easyUninit != null) Cleanup(() => easyUninit());
        if (spaceUninit != null) Cleanup(() => spaceUninit());
        easyStop = spaceStop = transferUninit = easyUninit = spaceUninit = null;
        families.Clear(); buffers.Clear(); perDeviceEffects.Clear(); ownedModes.Clear(); inventory = [];
        if (modules != null) Cleanup(modules.Dispose);
        modules = null;
        if (instanceMutex != null) { Cleanup(instanceMutex.ReleaseMutex); instanceMutex.Dispose(); instanceMutex = null; }
        if (errors.Count > 0) throw new AggregateException("原生灯效清理出现错误。", errors);
    }
    public void Dispose() => Stop();
    private static int FamilyOrder(DeviceFamily family) => family switch { DeviceFamily.GCard => 0, DeviceFamily.DRAM => 1, DeviceFamily.MBoard => 2, DeviceFamily.ControlBox => 3, DeviceFamily.KeyBoard => 4, _ => 5 };
    private static string Decode(byte[] bytes) { var length = Array.IndexOf(bytes, (byte)0); return Encoding.ASCII.GetString(bytes, 0, length < 0 ? bytes.Length : length); }
    private static void ValidateBuffer(iGameLEDDevice_Buffer b, DeviceFamily family)
    {
        if (b.Name?.Length != 128 || b.DeviceID?.Length != 128 || b.Channel?.Length != 16 || b.ChannelCount is < 0 or > 16) throw new InvalidDataException($"{family} 返回无效设备缓冲。");
        var channels = b.Channel.Take(b.ChannelCount).ToArray();
        if (channels.Select(c => c.ChannelIndex).Distinct().Count() != channels.Length) throw new InvalidDataException("SDK 返回重复通道索引。");
        foreach (var c in channels)
            if (c.Name?.Length != 128 || c.Points?.Length != 100 || c.ChannelIndex < 0 || c.MaxLength < 0 || c.Length < 0 || c.Length > Math.Min(c.MaxLength, 100)) throw new InvalidDataException("SDK 返回无效通道能力。");
    }
    public static void VerifyAbi()
    {
        if (Marshal.SizeOf<iGameLEDDevice_Buffer>() != 15776 || Marshal.SizeOf<iGameLEDChannel>() != 968 || Marshal.SizeOf<iGameEasyCalc_LEDParameter>() != 32 || Marshal.SizeOf<iGameSpaceCalc_LEDParameter>() != 36 || Marshal.SizeOf<iGameEasyCalc_StateRealityData>() != 24 || Marshal.OffsetOf<iGameLEDDevice_Buffer>(nameof(iGameLEDDevice_Buffer.PMode)).ToInt32() != 15768) throw new PlatformNotSupportedException("当前运行时的封送布局与分析基线不符。");
    }
    private static iGameEasyCalc_LEDParameter ToNative(EasyEffectParameters p) => new() { LEDType = (iGameEasyCalc_LEDType)p.Effect, Color = new() { R = p.Color.R, G = p.Color.G, B = p.Color.B }, Brightness = p.Brightness, Speed = p.Speed, Sensitivity = p.Sensitivity, LEDCount = p.LedCount, FPS = p.Fps, Direction = p.Direction };
    private static iGameSpaceCalc_LEDParameter ToNative(SpaceEffectParameters p) => new() { LEDType = (iGameSpaceCalc_LEDType)p.Effect, Color = new() { R = p.Color.R, G = p.Color.G, B = p.Color.B }, Brightness = p.Brightness, Speed = p.Speed, Sensitivity = p.Sensitivity, X_length = p.Width, Y_length = p.Height, FPS = p.Fps, Direction = p.Direction };
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void VoidCall();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CountCall();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void InfoCall(int index, ref iGameLEDDevice_Buffer buffer);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void DeviceCall(iGameLEDDevice_Buffer device);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void DeviceEffectCall(iGameLEDDevice_Buffer device, iGameEasyCalc_LEDParameter parameters);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void IntCall(int value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void EasyCall(iGameEasyCalc_LEDParameter parameters);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.I1)] private delegate bool CanRazerConnectCall();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SpaceCall(iGameSpaceCalc_LEDParameter parameters);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void StateCall(iGameEasyCalc_StateRealityData data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] [return: MarshalAs(UnmanagedType.Bool)] private delegate bool DeviceBoolCall(iGameLEDDevice_Buffer device);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void CommandCall(iGameLEDDevice_Buffer device, int command);
    private sealed class FamilyApi
    {
        private readonly VoidCall init, uninit;
        public readonly CountCall Count;
        public readonly InfoCall GetInfo;
        public readonly DeviceEffectCall SetDevice;
        public readonly DeviceCall SetEasy, SetSpace;
        public readonly IntCall SetFps;
        private bool initialized;
        public FamilyApi(NativeModuleSet modules, DeviceFamily family)
        {
            var prefix = $"iGame{family}";
            init = modules.Get<VoidCall>(prefix, "Init"); uninit = modules.Get<VoidCall>(prefix, "UnInit"); Count = modules.Get<CountCall>(prefix, "Get_Device_Count"); GetInfo = modules.Get<InfoCall>(prefix, "Get_Device_Info");
            SetDevice = modules.Get<DeviceEffectCall>(prefix, "Set_DeviceCalc"); SetEasy = modules.Get<DeviceCall>(prefix, "Set_EasyCalc"); SetSpace = modules.Get<DeviceCall>(prefix, "Set_SpaceCalc"); SetFps = modules.Get<IntCall>(prefix, "Set_FPS");
        }
        public void Initialize() { uninit(); init(); initialized = true; }
        public void Stop() { if (initialized) { initialized = false; uninit(); } }
    }
}
