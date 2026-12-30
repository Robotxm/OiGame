using System.Collections.Concurrent;

namespace OiGame.Lighting;

/// <summary>Explicitly synthetic device inventory; never discovers or writes physical hardware.</summary>
internal sealed class SimulatedLightingBackend : ILightingBackend
{
    private bool ready;
    public bool IsSimulated => true;
    public ConcurrentQueue<string> CallLog { get; } = new();
    public LightingRequest? LastRequest { get; private set; }
    public TemperatureInput? LastTemperature { get; private set; }
    public TemperatureBinding? LastTemperatureBinding { get; private set; }
    public IReadOnlyList<LightingDevice> Initialize(long generation)
    {
        ready = true;
        CallLog.Enqueue("Initialize");
        return Array.AsReadOnly(Enum.GetValues<DeviceFamily>().Select(f => new LightingDevice(new(f, $"DEMO-{f}"), f switch
        {
            DeviceFamily.GCard => "模拟显卡 RGB", DeviceFamily.MBoard => "模拟主板 ARGB", DeviceFamily.DRAM => "模拟内存 RGB",
            DeviceFamily.ControlBox => "模拟灯效控制盒", DeviceFamily.KeyBoard => "模拟键盘 RGB", _ => "模拟 USB 灯条"
        }, Array.AsReadOnly(new[] { new LightingChannel(0, "通道 1", 20, 100) }), generation, true, f == DeviceFamily.MBoard)).ToArray());
    }
    public void Apply(LightingRequest request)
    {
        if (!ready) throw new InvalidOperationException("后端未初始化。");
        LastRequest = request;
        if (request.Temperature is { } temperature) SetTemperature(temperature.Initial, temperature.Binding);
        foreach (var family in request.DeviceKeys.Select(k => k.Family).Distinct()) CallLog.Enqueue($"{family}.Set_FPS({request.Parameters.Fps})");
        foreach (var key in request.DeviceKeys) CallLog.Enqueue($"{key.Family}.Set_{request.Mode}({key.DeviceId})");
        if (request.Mode is CalculationMode.EasyCalc or CalculationMode.SpaceCalc) CallLog.Enqueue($"{request.Mode}.Calc_Effects");
    }
    public void SetTemperature(TemperatureInput input, TemperatureBinding binding) { LastTemperature = input; LastTemperatureBinding = binding; CallLog.Enqueue($"Set_StateReality({Math.Round(input.Celsius)})"); }
    public void SetOwnership(DeviceKey device, DeviceOwnership ownership) => CallLog.Enqueue($"{device}.Ownership({ownership})");
    public void Stop() { if (ready) CallLog.Enqueue("Stop"); ready = false; LastRequest = null; }
    public void Dispose() { Stop(); CallLog.Enqueue("Dispose"); }
}
