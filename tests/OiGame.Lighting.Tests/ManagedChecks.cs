using OiGame.Hardware.Devices;
using OiGame.Hardware.Lighting;
using OiGame.Lighting;

internal static class ManagedChecks
{
    public static void Run(Action<bool,string> check)
    {
        CorrectionChecks(check);
        GpuPerformanceChecks(check);
        using var sink = new Capture();
        var key = sink.Key;
        var request = new LightingRequest
        {
            DeviceKeys = [key],
            Effect = new GlobalLighting(new() { Effect = EasyEffect.Static, Color = new(6,20,255) }),
            Channels = [new() { Device = key, ChannelIndex = 0, Length = 2, ColorOrder = "BGR", Gain = new(1,.5f,1) },
                new() { Device = key, ChannelIndex = 1, Length = 1, Enabled = false }]
        };
        var scene = new ManagedLightingBackend.Scene(request,sink,0);
        scene.Render(0,[]);
        scene.Send();
        check(sink.Last.SequenceEqual(new Rgb[] {new(255,10,6),new(255,10,6),default,default,default,default}),
            "Managed channel gain, permutation, trailing slots and disabled output");
        check(scene.Next == long.MaxValue,"Constant effect has no refresh timer");
        var doubleFlash = request with { Channels = [], Effect = new GlobalLighting(new() { Effect = EasyEffect.Flicker, Speed = 5, Color = new(255,50,23) }) };
        scene = new(doubleFlash,sink,1000);
        foreach (var (elapsed,lit,next) in new[] { (0,true,100),(100,false,200),(200,true,300),(300,false,900),(899,false,900),(900,true,1000) })
        {
            scene.Render(1000+elapsed,[]);
            scene.Send();
            check(scene.Next==1000+next && sink.Last.All(c=>c==(lit ? new Rgb(255,50,23) : default)), "Flicker segment and deadline");
        }
        scene = new(request with { Channels = [],
            Effect = new GlobalLighting(new() { Effect = EasyEffect.RazerConnect, Brightness = .5f }) },sink,0);
        scene.Render(0,[],[new(255,3,99),new(32,66,22),new(8,4,2)]);
        scene.Send();
        check(scene.Chroma && sink.Last[0]==new Rgb(127,1,49) && sink.Last[1]==new Rgb(16,33,11) &&
            sink.Last[3]==sink.Last[0],"Chroma shares raw samples and scales brightness once");
        scene=new(request with { Channels=[new() { Device=key, ChannelIndex=0, Length=2 },
            new() { Device=key, ChannelIndex=1, Length=3 }],
            Effect = new GlobalLighting(new() { Effect=EasyEffect.StarryNight, Color=new(120,132,253) }) },sink,0);
        bool sameStrip=true;
        for(int i=0;i<100;i++)
        {
            scene.Render(37*i,[]);
            scene.Send();
            sameStrip &= sink.Last.AsSpan(0,2).SequenceEqual(sink.Last.AsSpan(3,2)) && sink.Last[2]==default;
        }
        check(sameStrip,"Different channel lengths preserve a shared star field");
        var ring=new float[64*MusicPacket.Size];
        ring[0]=.2f;
        ring[MusicPacket.Size]=0;
        ring[2*MusicPacket.Size]=.15f;
        scene=new(request with { Channels=[],
            Effect = new GlobalLighting(new() { Effect=EasyEffect.MusicA,Sensitivity=10 }) },sink,0);
        scene.RenderAudio(0,ring,0);
        scene.Send();
        check(sink.Last.All(c=>c==default) && scene.Next>0 && scene.Next!=long.MaxValue,"Empty input waits for first packet");
        scene.RenderAudio(10,ring,1);
        scene.RenderAudio(50,ring,3);
        scene.Send();
        check(sink.Last[0].R==255 && sink.Last[1]==default && sink.Last[2].R==255,
            "Independent FPS consumes all PCM packets in order");
        var snapshot=sink.Last;
        scene.RenderAudio(90,ring,3);
        scene.Send();
        check(snapshot.SequenceEqual(sink.Last),"Empty capture does not advance music");
        var spatial = request with {
            Effect = new SpatialLighting(new() { Effect = SpaceEffect.Rainbow, Fps = 50 }),
            Channels = [new() { Device = key, ChannelIndex = 1, Length = 2, Points = [new(0,1),new(50,1)] }] };
        scene = new(spatial,sink,100);
        scene.Render(100,[]);
        scene.Send();
        check(sink.Last[0] == default && sink.Last[3] == new Rgb(255,81,0) && sink.Last[4] == new Rgb(0,174,255),
            "Managed sparse scene uses physical channel offsets");
        check(scene.Next == 120,"50 FPS timing");
        scene = new(spatial with { Effect = new SpatialLighting(new() { Effect = SpaceEffect.SpatialColor, Fps = 50 }) },sink,100);
        scene.Render(100,[]); scene.Send();
        check(scene.Next==120 && sink.Last[4]==default,"SpatialColor schedules its second frame");
        scene.Render(120,[]); scene.Send();
        check(sink.Last[4]!=default,"SpatialColor reaches the second row");
        var binding = new TemperatureBinding("gpu");
        scene = new(request with { Channels = [], Effect = new GlobalLighting(new() { Effect = EasyEffect.StatusDisplay },
            new(binding, new("gpu",45,DateTimeOffset.UtcNow))) },sink,0);
        scene.Render(0,[]); scene.Send();
        check(sink.Last[0] == new Rgb(255,206,10),"Normal temperature color");
        scene.SetTemperature(87,binding);
        scene.Render(5,[]); scene.Send();
        check(sink.Last[0] == new Rgb(255,0,0),"High temperature color");
        using var backend = new ManagedLightingBackend([DeviceFamily.ControlBox]);
        var other = new Capture("other");
        backend.Add(sink);
        backend.Add(other);
        backend.Apply(request with { Effect = new DeviceLighting((EasyEffectParameters)request.Parameters) });
        backend.Apply(request with { Effect = new GlobalLighting(new() { Effect = EasyEffect.Sleep }) });
        check(sink.Last.All(c => c == default),"Shared scene replaced individual effect");
        backend.Apply(new LightingRequest { DeviceKeys = [other.Key], Effect = new GlobalLighting(new() { Effect = EasyEffect.Sleep }) });
        check(sink.Last[0] == new Rgb(255,10,6) && other.Last[0] == default,
            "Omitted shared scene targets recover their previous effect and channel settings");
        if (Environment.GetCommandLineArgs().Contains("--chroma-probe"))
        {
            for(int i=0;i<3;i++)
            {
                if(i==2)
                {
                    Thread.Sleep(2150);
                    backend.Pump();
                    check(backend.ChromaCounts==default,"Idle subscription released");
                }
                backend.Apply(new LightingRequest { DeviceKeys=[key,other.Key],
                    Effect = new GlobalLighting(new() { Effect=EasyEffect.RazerConnect, Fps=50 }) });
                bool nonBlack=false;
                for(int j=0;j<50 || (j<260 && backend.ChromaCounts.Received<12);++j)
                {
                    Thread.Sleep(25);
                    backend.Pump();
                    nonBlack |= sink.Last.Any(x=>x!=default);
                }
                check(sink.Last.SequenceEqual(other.Last),"Live Chroma sample shared across both fake outputs");
                var counts=backend.ChromaCounts;
                Console.WriteLine($"Live Chroma cycle {i+1}, events={counts.Received}, nonblack inputs={counts.NonBlack}, nonblack outputs={nonBlack}");
                check(counts.Received>=12 && (counts.NonBlack==0 || nonBlack),"Broadcast receives live events and forwards colors");
                backend.Apply(new LightingRequest { DeviceKeys=[key,other.Key],Effect = new GlobalLighting(new() { Effect=EasyEffect.Sleep }) });
                check(sink.Last.All(c=>c==default),"Chroma output stops immediately");
            }
        }
        check(typeof(LightingCoordinator).Assembly.GetType("OiGame.Lighting.NativeLightingBackend") == null,
            "Legacy DLL loader excluded from production");
    }
    private static void GpuPerformanceChecks(Action<bool, string> check)
    {
        using var backend = new ManagedLightingBackend([DeviceFamily.GCard, DeviceFamily.ControlBox]);
        var gpu = new Capture("gpu", DeviceFamily.GCard, 1, 20);
        var box = new Capture();
        backend.Add(gpu);
        backend.Add(box);
        var rainbow = new LightingRequest { DeviceKeys = [gpu.Key, box.Key] };
        backend.Apply(rainbow);
        var original = gpu.Last;
        var other = box.Last;
        check(!gpu.Performance && original[0] != original[16], "Default GPU rainbow is per-pixel");

        backend.SetGpuPerformanceMode(true);
        check(gpu.Performance && !ReferenceEquals(original, gpu.Last) && original.SequenceEqual(gpu.Last) &&
            ReferenceEquals(other, box.Last), "Toggle resends the current multicolor frame only to the GPU");
        Span<byte> packet = stackalloc byte[Led2.MaximumPacket];
        var size = Led2.Encode(Led2Type.N, gpu.Last, gpu.Performance, packet);
        var first = original[16]; // LED2 N maps logical index 16 to physical slot 0.
        check(size == 65 && packet[(size-5)..(size-2)].SequenceEqual([first.R, first.G, first.B]),
            "Forced performance mode uses the mapped first RGB, including on a multicolor frame");
        backend.SetGpuPerformanceMode(false);
        check(!gpu.Performance && original.SequenceEqual(gpu.Last) &&
            Led2.Encode(Led2Type.N, gpu.Last, gpu.Performance, packet) == 141, "Switching off restores the full frame");

        backend.Apply(new LightingRequest { DeviceKeys = [gpu.Key],
            Effect = new DeviceLighting(new() { Effect = EasyEffect.Static, Color = new(1, 2, 3) }) });
        check(!gpu.Performance, "Uniform frames also use the normal format when disabled");
        backend.SetGpuPerformanceMode(true);
        check(gpu.Performance && gpu.Last[0] == new Rgb(1, 2, 3), "Static per-device lights switch without a timer");
        backend.Apply(rainbow);
        check(gpu.Performance && !box.Performance, "Global scene uses the preference for GPUs only");
        backend.Apply(rainbow with { DeviceKeys = [box.Key] });
        check(gpu.Performance && gpu.Last[0] == new Rgb(1, 2, 3), "Restored per-device scenes use the current preference");

        var spatial = new LightingRequest
        {
            DeviceKeys = [gpu.Key], Effect = new SpatialLighting(new()),
            Channels = [new() { Device = gpu.Key, ChannelIndex = 0, Length = 2, Points = [new(0, 1), new(50, 1)] }]
        };
        backend.Apply(spatial);
        check(gpu.Performance && gpu.Last[0] != gpu.Last[1], "Spatial effects force single-color output without losing the rendered pixels");
        using var restarted = new ManagedLightingBackend([DeviceFamily.GCard], gpuPerformanceMode: true);
        var second = new Capture("gpu", DeviceFamily.GCard, 1, 20);
        restarted.Add(second);
        restarted.Apply(spatial);
        check(second.Performance, "New sessions use the saved mode on the first submission");

        var another = new Capture("another", DeviceFamily.GCard, 1, 20);
        restarted.Add(another);
        restarted.Apply(new LightingRequest { DeviceKeys = [another.Key], Effect = new DeviceLighting(new() { Effect = EasyEffect.Static }) });
        second.FailWrite = true;
        bool reported = false;
        try { restarted.SetGpuPerformanceMode(false); }
        catch (AggregateException e) when (e.InnerExceptions is [IOException]) { reported = true; }
        check(reported && !another.Performance, "A failed GPU write is reported without skipping the next card");
    }

    private static void CorrectionChecks(Action<bool, string> check)
    {
        var random = new Random(113);
        RgbGain[] gains = [RgbGain.Identity, new(.25f, .5f, 1f), new(.27f, .83f, .99f),
            new(1, .99999994f, .33333334f), new(0, 0, 0), new(1.5f, -.1f, .5f)];
        foreach (var order in new[] { "RGB", "RBG", "GRB", "GBR", "BRG", "BGR" })
        {
            var actual = new Rgb[104];
            var expected = new Rgb[actual.Length];
            foreach (var gain in gains)
            {
                var correction = new ChannelCorrection(gain, order);
                for (int length = 0; length <= 100; length++)
                {
                    // Vary the byte alignment and compare the padding on both sides as well.
                    int offset = 1 + length % 3;
                    random.NextBytes(System.Runtime.InteropServices.MemoryMarshal.AsBytes(actual.AsSpan()));
                    actual.AsSpan().CopyTo(expected);
                    var channel = actual.AsSpan(offset, length);
                    for (int i = 0; i < channel.Length; i++)
                        expected[offset + i] = channel[i].Correct(gain.R, gain.G, gain.B, order);
                    correction.Apply(channel);
                    if (!actual.AsSpan().SequenceEqual(expected))
                        throw new InvalidOperationException($"Calibration mismatch for {order}, {gain}, length {length}");
                }
            }
            check(true, $"Scalar-equivalent {order} calibration for lengths 0..100 including adjacent channels");
        }
    }

    private sealed class Capture(string id = "offline", DeviceFamily family = DeviceFamily.ControlBox,
        int channels = 2, int capacity = 3) : IRgbOutput
    {
        public DeviceKey Key => new(family,id);
        public string Name => "offline";
        public int Count => channels * capacity;
        public int ChannelCount => channels;
        public int Capacity(int channel) => capacity;
        public bool WindowsLighting => false;
        public Rgb[] Last = [];
        public bool Performance { get; private set; }
        public bool FailWrite { get; set; }
        public void Submit(ReadOnlySpan<Rgb> colors,ReadOnlySpan<int> lengths,bool performance)
        {
            if (FailWrite) throw new IOException("Offline write failure");
            Last = colors.ToArray();
            Performance = performance;
        }
        public void SetWindowsControl(bool enabled) => throw new NotSupportedException();
        public void Dispose() { }
    }
}
