using System.Diagnostics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using OiGame.Hardware.Lighting;
using OiGame.Lighting;

// Real frame construction and calibration, no device enumeration, timers or output drivers.
internal static class LightingBenchmarks
{
    public static void Run()
    {
        Console.WriteLine($"Runtime {Environment.Version}, Vector128={Vector128.IsHardwareAccelerated}, SSSE3={Ssse3.IsSupported}, AVX2={Avx2.IsSupported}");
        var gain = new RgbGain(.27f, .83f, .99f);
        Measure("Rainbow-RGB", 100, 1, "RGB", RgbGain.Identity);
        Measure("Rainbow-GRB", 5, 1, "GRB", RgbGain.Identity);
        Measure("Rainbow-GRB", 60, 1, "GRB", RgbGain.Identity);
        Measure("Rainbow-GRB", 60, 10, "GRB", RgbGain.Identity);
        Measure("Rainbow-BGR-gain", 100, 1, "BGR", gain);
        Measure("SpaceRainbow-BGR-gain", 100, 1, "BGR", gain, spatial: true);
    }

    private static void Measure(string name, int length, int strips, string order, RgbGain gain, bool spatial = false)
    {
        using var output = new OfflineOutput(length, strips);
        var channels = Enumerable.Range(0, strips).Select(index => new ChannelConfiguration
        {
            Device = output.Key, ChannelIndex = index, Length = length, ColorOrder = order, Gain = gain,
            Points = spatial ? Enumerable.Range(0, length).Select(i => new LedPoint(i, i * 37 % 100)).ToArray() : []
        }).ToArray();
        LightingMode effect = spatial
            ? new SpatialLighting(new() { Effect = SpaceEffect.Rainbow })
            : new GlobalLighting(new() { Effect = EasyEffect.Rainbow, LedCount = length });
        var request = new LightingRequest { Effect = effect, DeviceKeys = [output.Key], Channels = channels };
        var scene = new ManagedLightingBackend.Scene(request, output, 0);
        var samples = new double[9];
        int iterations = spatial ? 4_000 : 20_000;
        long now = 0;
        for (int i = 0; i < 10_000; i++) scene.Render(now += 10, []);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (int round = 0; round < samples.Length; round++)
        {
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < iterations; i++) scene.Render(now += 10, []);
            samples[round] = Stopwatch.GetElapsedTime(start).TotalNanoseconds / iterations;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        scene.Send(); // Observe the final frame outside the measurement.
        Array.Sort(samples);
        Console.WriteLine(FormattableString.Invariant(
            $"{name} {strips}x{length} {samples[samples.Length / 2]:F1} ns/frame {allocated} B total checksum={output.Checksum:X8}"));
        if (allocated != 0) throw new InvalidOperationException("Unexpected frame allocation.");
    }

    private sealed class OfflineOutput(int length, int strips) : IRgbOutput
    {
        public DeviceKey Key => new(DeviceFamily.ControlBox, "benchmark");
        public string Name => "benchmark";
        public int Count => length * strips;
        public int ChannelCount => strips;
        public int Capacity(int channel) => length;
        public bool WindowsLighting => false;
        public uint Checksum { get; private set; }
        public void Submit(ReadOnlySpan<Rgb> colors, ReadOnlySpan<int> lengths, bool performance)
        {
            foreach (var color in colors)
                Checksum = unchecked(Checksum * 31 + (uint)(color.R << 16 | color.G << 8 | color.B));
        }
        public void SetWindowsControl(bool enabled) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
