using OiGame.Hardware.Lighting;
using OiGame.Lighting;
using Windows.Devices.Enumeration;
using Windows.Devices.Lights;
using Windows.UI;

namespace OiGame.App;

// Windows exposes some memory modules as LampArray devices. Never infer an SMBus address.
internal sealed class MemoryLighting : IRgbOutput
{
    private readonly LampArray lamp;
    private readonly int[] indices;
    private readonly Color[] frame;
    private bool owned;

    private MemoryLighting(LampArray lamp, DeviceInformation info)
    {
        this.lamp = lamp;
        Name = info.Name;
        Key = new(DeviceFamily.DRAM, info.Id);
        frame = new Color[lamp.LampCount];
        indices = Enumerable.Range(0, frame.Length).ToArray();
    }
    public string Name { get; }
    public DeviceKey Key { get; }
    public int Count => frame.Length;
    public bool WindowsLighting => true;

    public static IEnumerable<IRgbOutput> Discover()
    {
        var devices = DeviceInformation.FindAllAsync(LampArray.GetDeviceSelector()).AsTask().GetAwaiter().GetResult();
        foreach (var info in devices)
        {
            if (!info.IsEnabled || !IsMemory(info.Name)) continue;
            var lamp = LampArray.FromIdAsync(info.Id).AsTask().GetAwaiter().GetResult();
            if (lamp != null && lamp.IsConnected && lamp.LampCount is > 0 and <= 100)
                yield return new MemoryLighting(lamp,info);
        }
    }

    private static bool IsMemory(string name)
    {
        foreach (string part in name.Split([' ', '-', '_', '/', '(', ')'], StringSplitOptions.RemoveEmptyEntries))
            if (part.ToUpperInvariant() is "DIMM" or "DRAM" or "DDR4" or "DDR5" or "RAM") return true;
        return false;
    }

    public void Submit(ReadOnlySpan<Rgb> colors, ReadOnlySpan<int> lengths, bool performance)
    {
        if (!lamp.IsConnected || colors.Length != frame.Length) throw new IOException("内存灯光设备已断开。");
        for (int i = 0; i < colors.Length; ++i)
            frame[i] = Color.FromArgb(255,colors[i].R,colors[i].G,colors[i].B);
        if (!owned) SetWindowsControl(false);
        lamp.SetColorsForIndices(frame, indices);
    }
    public void SetWindowsControl(bool enabled)
    {
        lamp.IsEnabled = !enabled;
        owned = !enabled;
    }
    public void Dispose() { if (owned && lamp.IsConnected) SetWindowsControl(true); }
}
