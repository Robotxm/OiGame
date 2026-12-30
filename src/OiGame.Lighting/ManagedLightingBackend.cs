using System.Diagnostics;
using OiGame.Hardware.Lighting;
using OiGame.Hardware.Devices;

namespace OiGame.Lighting;

public interface IRgbOutput : IDisposable
{
    DeviceKey Key { get; }
    string Name { get; }
    int Count { get; }
    int ChannelCount => 1;
    int Capacity(int channel) => Count;
    int DefaultLength(int channel) => Capacity(channel);
    string DefaultOrder => "RGB";
    bool WindowsLighting { get; }
    void Submit(ReadOnlySpan<Rgb> colors, ReadOnlySpan<int> lengths, bool performance);
    void SetWindowsControl(bool enabled);
}

public sealed class ManagedLightingBackend : ILightingBackend
{
    private readonly DeviceFamily[] enabled;
    private readonly Action<string>? diagnostic;
    private readonly Func<IEnumerable<IRgbOutput>>? discover;
    private readonly Dictionary<DeviceKey, IRgbOutput> outputs = [];
    private readonly Dictionary<DeviceKey, Scene> scenes = [];
    private readonly Dictionary<DeviceKey, LightingRequest> saved = [];
    // OiGame sets a device preference for the session. Other callers can use the per-request flag.
    private bool? gpuPerformanceMode;
    private readonly float[] bands = new float[MusicPacket.Size];
    private readonly float[] audioBatch = new float[MusicPacket.Size*32];
    private readonly float[] audioRing = new float[MusicPacket.Size*64];
    private long audioCount;
    private Nvidia? driver;
    private Mutex? mutex;
    private Loopback? audio;
    private ChromaBroadcast? chroma;
    private readonly Rgb[] broadcast = new Rgb[100];
    private long lastChroma = -1;
    private long chromaStartedAt, chromaDiagnosticAt, chromaIdleUntil = long.MaxValue, chromaRetryAt;
    private int observedEvents;
    private bool retrying;
    internal (int Received,int NonBlack) ChromaCounts =>
        chroma == null ? default : (chroma.History.Received,chroma.History.NonBlack);
    private bool exclusive, disposed;
    private long lastAudio = -1;
    public bool IsSimulated => false;

    public ManagedLightingBackend(IEnumerable<DeviceFamily> enabled, Action<string>? diagnostic = null,
        Func<IEnumerable<IRgbOutput>>? discover = null, bool? gpuPerformanceMode = null)
    {
        this.enabled = enabled.Distinct().ToArray();
        this.diagnostic = diagnostic;
        this.discover = discover;
        this.gpuPerformanceMode = gpuPerformanceMode;
    }

    public IReadOnlyList<LightingDevice> Initialize(long generation) => Initialize(generation, queryIdentity: true);

    public IReadOnlyList<LightingDevice> Initialize(long generation, bool queryIdentity)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (mutex != null) throw new InvalidOperationException("灯效已启动。");
        foreach (var name in new[] { "iGameCenter", "iGameCenter.Service" })
        {
            var processes = Process.GetProcessesByName(name);
            foreach (var p in processes) p.Dispose();
            if (processes.Length > 0) throw new LightingBusyException(name);
        }
        mutex = new Mutex(false, @"Local\OiGame.NativeLighting.SingleOwner");
        try
        {
            try { exclusive = mutex.WaitOne(0); } catch (AbandonedMutexException) { exclusive = true; }
            if (!exclusive) throw new LightingBusyException("OiGame");
            if (enabled.Contains(DeviceFamily.GCard) && File.Exists(Path.Combine(Environment.SystemDirectory, "nvapi64.dll")))
            {
                try
                {
                    driver = new Nvidia();
                    foreach (var gpu in driver.Enumerate().Where(g => g.Colorful))
                    {
                        string? led2Error = null;
                        try
                        {
                            if (driver.IdentifyLed2(gpu, queryIdentity) is { } type)
                            {
                                Add(new Led2Output(driver, gpu, type));
                                diagnostic?.Invoke($"{gpu.Name} ({gpu.Id}) 已识别 LED2 {type}。");
                                continue;
                            }
                        }
                        catch (Exception ex) { led2Error = ex.Message; }
                        try
                        {
                            if (driver.IdentifyLed3(gpu, queryIdentity) is { } type)
                            {
                                Add(new Led3Output(driver, gpu, type));
                                diagnostic?.Invoke($"{gpu.Name} ({gpu.Id}) 已识别 LED3 {type} (0x{(ushort)type:X4})。");
                                continue;
                            }
                            diagnostic?.Invoke($"{gpu.Name} 未返回已知 LED3 型号。");
                        }
                        catch (Exception ex) { diagnostic?.Invoke($"{gpu.Name} LED3 识别失败，{ex.Message}"); }
                        if (led2Error != null) diagnostic?.Invoke($"{gpu.Name} LED2 识别失败，{led2Error}");
                    }
                }
                catch (Exception ex) { diagnostic?.Invoke($"显卡灯效不可用，{ex.Message}"); }
            }
            if (enabled.Any(f => f is DeviceFamily.USBLED or DeviceFamily.ControlBox or DeviceFamily.MBoard))
            {
                try
                {
                    foreach (var info in Hid.Find(UsbLed.Vendor))
                    {
                        if (UsbLed.Matches(info)) Add(new UsbOutput(new UsbLed(info)));
                        if (HidLighting.ControlBox(info)) Add(new HidOutput(info, DeviceFamily.ControlBox));
                        if (info is { UsagePage: 0xff01, OutputBytes: 65, Product: 0x1000 or 0x1004 or 0x1005 or 0x1006 or 0x1007 or 0x1018 })
                            Add(new HidOutput(info, DeviceFamily.MBoard));
                    }
                }
                catch (Exception ex) { diagnostic?.Invoke($"USB 灯效不可用，{ex.Message}"); }
            }
            if (enabled.Contains(DeviceFamily.KeyBoard))
            {
                try
                {
                    foreach (var info in Hid.Find(0x362d))
                        if (HidLighting.Keyboard(info)) Add(new HidOutput(info, DeviceFamily.KeyBoard));
                }
                catch (Exception ex) { diagnostic?.Invoke($"键盘灯效不可用，{ex.Message}"); }
            }
            if (discover != null)
            {
                try { foreach (var device in discover()) Add(device); }
                catch (Exception ex) { diagnostic?.Invoke($"设备枚举失败，{ex.Message}"); }
            }
            return outputs.Values.Select(d => new LightingDevice(d.Key, d.Name,
                Enumerable.Range(0, d.ChannelCount).Select(i => new LightingChannel(i,
                    d.ChannelCount == 1 ? "RGB" : $"RGB {i+1}", d.DefaultLength(i), d.Capacity(i), d.DefaultOrder)).ToArray(), generation, false, d.WindowsLighting)).ToArray();
        }
        catch { Stop(); throw; }
    }

    internal void Add(IRgbOutput output)
    {
        if (!enabled.Contains(output.Key.Family) || output.Count is < 1 or > 600 || !outputs.TryAdd(output.Key, output))
            output.Dispose();
    }

    public void Apply(LightingRequest request)
    {
        long now = Environment.TickCount64;
        var next = new List<Scene>();
        if (request.Effect is GlobalLighting or SpatialLighting)
        {
            foreach (var (key, old) in scenes)
            {
                if (old.Request.Mode != request.Mode || request.DeviceKeys.Contains(key)) continue;
                // Restore the previous per-device scene, or the factory Rainbow if none was submitted.
                var restore = saved.GetValueOrDefault(key) ?? new LightingRequest {
                    Effect = new DeviceLighting(new()), DeviceKeys = [key], GpuPerformanceMode = old.Request.GpuPerformanceMode
                };
                next.Add(new Scene(restore,old.Output,now));
            }
        }
        foreach (var key in request.DeviceKeys) next.Add(new Scene(request,outputs[key],now));
        try
        {
            foreach (var scene in next) Render(scene, now);
            foreach (var scene in next)
            {
                try { scene.Send(gpuPerformanceMode); }
                catch { scenes.Remove(scene.Output.Key); throw; }
                scenes[scene.Output.Key] = scene;
                if (scene.Request.Effect is DeviceLighting) saved[scene.Output.Key] = scene.Request;
            }
        }
        finally { CloseUnusedInputs(); }
    }

    private void Render(Scene scene, long now)
    {
        if (scene.Music)
        {
            audio ??= new Loopback();
            if (lastAudio != now)
            {
                int count=audio.ReadMusic(audioBatch);
                for(int i=0;i<count;++i)
                {
                    audioBatch.AsSpan(i*MusicPacket.Size,MusicPacket.Size)
                        .CopyTo(audioRing.AsSpan((int)(audioCount%64)*MusicPacket.Size));
                    ++audioCount;
                }
                lastAudio=now;
            }
            scene.RenderAudio(now,audioRing,audioCount);
            return;
        }
        if (scene.Chroma && lastChroma != now)
        {
            try
            {
                if (chroma == null || chromaIdleUntil != long.MaxValue)
                {
                    if (chroma == null) chroma = new ChromaBroadcast();
                    else chroma.History.Reset();
                    observedEvents = 0;
                    retrying = false;
                    chromaIdleUntil = long.MaxValue;
                    chromaStartedAt = now;
                    chromaDiagnosticAt = chromaRetryAt = now + 3000;
                }
                int received = chroma.History.Received;
                if (received != observedEvents)
                {
                    if (observedEvents == 0)
                        diagnostic?.Invoke($"雷蛇 Chroma {(retrying ? "重新订阅" : "开始接收")}后 {now - chromaStartedAt} 毫秒读到首个颜色事件。");
                    observedEvents = received;
                    chromaRetryAt = now + 3000;
                    retrying = false;
                }
                if (now >= chromaRetryAt)
                {
                    // A session can be silently lost on a service restart. Black frames are valid events.
                    if (!retrying)
                        diagnostic?.Invoke(observedEvents == 0
                            ? "雷蛇 Chroma 已订阅，3 秒内未收到首个颜色事件，正在重新订阅。"
                            : "雷蛇 Chroma 连续 3 秒未收到新的颜色事件，正在重新订阅。");
                    retrying = true;
                    chroma.Dispose();
                    chroma = null;
                    chroma = new ChromaBroadcast();
                    observedEvents = 0;
                    chromaStartedAt = now;
                    chromaRetryAt = now + 15000;
                    chromaDiagnosticAt = now + 3000;
                }
                chroma.History.Copy(now,broadcast);
                if (now >= chromaDiagnosticAt && chroma.History.Received != 0)
                {
                    chromaDiagnosticAt = long.MaxValue;
                    if (chroma.History.NonBlack == 0)
                        diagnostic?.Invoke("雷蛇 Chroma 已连接，当前广播一直为黑色。请检查联动设置和上游灯效。");
                }
                lastChroma = now;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException
                or System.ComponentModel.Win32Exception or PlatformNotSupportedException or InvalidOperationException)
            {
                diagnostic?.Invoke($"Chroma Broadcast 初始化失败，{ex.Message}");
                throw new LightingInputException(LightingIssue.Chroma,"无法接收雷蛇 Chroma 广播。");
            }
        }
        scene.Render(now, bands, broadcast);
    }

    private void CloseUnusedInputs(bool stop = false)
    {
        if (audio == null && chroma == null) return;
        bool needAudio = false, needChroma = false;
        foreach (var scene in scenes.Values)
        {
            needAudio |= scene.Music;
            needChroma |= scene.Chroma;
        }
        if (chroma != null && !needChroma)
        {
            // Avoid back-to-back UnInit/Init on a quick effect switch. Pump wakes to release an idle session.
            long now = Environment.TickCount64;
            if (chromaIdleUntil == long.MaxValue) chromaIdleUntil = now + 2000;
            if (stop || now >= chromaIdleUntil)
            {
                chroma.Dispose();
                chroma = null;
                chromaIdleUntil = long.MaxValue;
            }
            lastChroma = -1;
            broadcast.AsSpan().Clear();
        }
        if (audio != null && !needAudio)
        {
            audio.Dispose();
            audio = null;
            lastAudio = -1;
            audioCount=0;
            Array.Clear(audioRing);
            Array.Clear(audioBatch);
        }
    }

    internal int Pump()
    {
        long now = Environment.TickCount64;
        long due = long.MaxValue;
        foreach (var scene in scenes.Values)
        {
            if (scene.Next <= now)
            {
                try { Render(scene, now); scene.Send(gpuPerformanceMode); }
                catch (Exception ex)
                {
                    scene.Failed = true;
                    scene.Next = long.MaxValue;
                    diagnostic?.Invoke($"{scene.Output.Name} 已停止刷新，{ex.Message}");
                }
            }
            due = Math.Min(due, scene.Next);
        }
        CloseUnusedInputs();
        if (chroma != null) due = Math.Min(due, chromaIdleUntil);
        return due == long.MaxValue ? Timeout.Infinite : (int)Math.Max(1, due - Environment.TickCount64);
    }

    public void SetTemperature(TemperatureInput input, TemperatureBinding binding)
    {
        foreach (var scene in scenes.Values)
        {
            if (scene.Request.Temperature?.Binding != binding) continue;
            scene.SetTemperature(input.Celsius, binding);
            scene.Render(Environment.TickCount64, bands);
            scene.Send(gpuPerformanceMode);
        }
    }

    public void SetGpuPerformanceMode(bool enabled)
    {
        if (gpuPerformanceMode == enabled) return;
        gpuPerformanceMode = enabled;
        // Resend the cached frame, including static effects, without restarting animation or input capture.
        List<Exception>? failures = null;
        foreach (var scene in scenes.Values)
        {
            if (scene.Failed || scene.Output.Key.Family != DeviceFamily.GCard) continue;
            try { scene.Send(enabled); }
            catch (Exception ex) { (failures ??= []).Add(ex); }
        }
        if (failures != null) throw new AggregateException(failures);
    }

    public void SetOwnership(DeviceKey device, DeviceOwnership ownership)
    {
        if (outputs[device] is HidOutput keyboard && device.Family == DeviceFamily.KeyBoard &&
            ownership is DeviceOwnership.Via or DeviceOwnership.Application)
            keyboard.KeyboardMode(ownership == DeviceOwnership.Application);
        else if (ownership is not (DeviceOwnership.Application or DeviceOwnership.WindowsDynamicLighting))
            throw new ArgumentException("该接口不支持移交给外部控制器。");
        else outputs[device].SetWindowsControl(ownership == DeviceOwnership.WindowsDynamicLighting);
        scenes.Remove(device);
        CloseUnusedInputs();
    }

    public void Stop()
    {
        scenes.Clear();
        saved.Clear();
        try
        {
            CloseUnusedInputs(stop:true);
            foreach (var output in outputs.Values)
                try { output.Dispose(); } catch (Exception ex) { diagnostic?.Invoke(ex.Message); }
            outputs.Clear();
            driver?.Dispose();
            driver = null;
        }
        finally
        {
            if (exclusive) mutex!.ReleaseMutex();
            exclusive = false;
            mutex?.Dispose();
            mutex = null;
        }
    }
    public void Dispose() { Stop(); disposed = true; }

    // A flat controller stream is exposed in strips of at most 100 LEDs. No inferred physical zones.
    private sealed class HidOutput(HidInterface info, DeviceFamily family) : IRgbOutput
    {
        private Hid? hid;
        public DeviceKey Key { get; } = new(family,info.Path);
        public string Name => family switch {
            DeviceFamily.ControlBox => "iGame Control Box",
            DeviceFamily.MBoard => $"iGame 主板 {info.Product:X4}（物理顺序）",
            _ => $"iGame 键盘 {info.Product:X4}（物理顺序）"
        };
        public int Count { get; } = family switch {
            DeviceFamily.ControlBox => 600, DeviceFamily.MBoard => 20 * HidLighting.BoardBlocks(info.Product),
            _ => HidLighting.KeyboardCount(info.Product)
        };
        public int ChannelCount => family == DeviceFamily.ControlBox ? 10 : (Count + 99) / 100;
        public int Capacity(int channel) => family == DeviceFamily.ControlBox ? 60 : Math.Min(100,Count-channel*100);
        public int DefaultLength(int channel) => family == DeviceFamily.ControlBox ? HidLighting.ControlBoxDefaults[channel] : Capacity(channel);
        public string DefaultOrder => family == DeviceFamily.ControlBox ? "GRB" : "RGB";
        public bool WindowsLighting => false;
        private void Send(ReadOnlySpan<byte> bytes)
        {
            hid ??= new Hid(info);
            while (!bytes.IsEmpty) { hid.Write(bytes[..65]); bytes = bytes[65..]; }
        }
        public void Submit(ReadOnlySpan<Rgb> colors, ReadOnlySpan<int> lengths, bool performance)
        {
            Span<byte> bytes = stackalloc byte[31*65];
            int length = family switch {
                DeviceFamily.ControlBox => HidLighting.EncodeControlBox(colors, lengths, bytes),
                DeviceFamily.MBoard => HidLighting.EncodeBoard(info.Product,1,colors,bytes),
                _ => HidLighting.EncodeKeyboard(info.Product,colors,bytes)
            };
            Send(bytes[..length]);
        }
        public void KeyboardMode(bool application)
        {
            if (info.Product != 0x171f) throw new ArgumentException("当前仅支持 MAG60 的 VIA 切换。");
            Span<byte> bytes = stackalloc byte[130];
            int length = HidLighting.Mag60Mode(application, bytes);
            Send(bytes[..length]);
        }
        public void SetWindowsControl(bool enabled) { if (enabled) throw new NotSupportedException(); }
        public void Dispose() => hid?.Dispose();
    }

    private sealed class UsbOutput(UsbLed device) : IRgbOutput
    {
        public DeviceKey Key { get; } = new(DeviceFamily.USBLED, device.Id);
        public string Name => $"iGame USB {device.Model}";
        public int Count => device.Count;
        public bool WindowsLighting => false;
        public void Submit(ReadOnlySpan<Rgb> colors, ReadOnlySpan<int> lengths, bool performance) => device.Submit(colors);
        public void SetWindowsControl(bool enabled) { if (enabled) throw new NotSupportedException(); }
        public void Dispose() => device.Dispose();
    }

    private sealed class Led2Output(Nvidia driver, Gpu gpu, Led2Type type) : IRgbOutput
    {
        public DeviceKey Key { get; } = new(DeviceFamily.GCard, gpu.Id);
        public string Name => gpu.Name;
        public int Count { get; } = Led2.Order(type).Length;
        public bool WindowsLighting => false;
        public void Submit(ReadOnlySpan<Rgb> colors, ReadOnlySpan<int> lengths, bool performance) => driver.WriteLed2(gpu, colors, performance);
        public void SetWindowsControl(bool enabled) { if (enabled) throw new NotSupportedException(); }
        public void Dispose() { }
    }

    private sealed class Led3Output(Nvidia driver, Gpu gpu, Led3Type type) : IRgbOutput
    {
        public DeviceKey Key { get; } = new(DeviceFamily.GCard, gpu.Id);
        public string Name => gpu.Name;
        public int Count { get; } = Led3.Count(type);
        public bool WindowsLighting => false;
        public void Submit(ReadOnlySpan<Rgb> colors, ReadOnlySpan<int> lengths, bool performance) => driver.WriteLed3(gpu, colors, performance);
        public void SetWindowsControl(bool enabled) { if (enabled) throw new NotSupportedException(); }
        public void Dispose() { }
    }

    internal sealed class Scene
    {
        public readonly LightingRequest Request;
        public readonly IRgbOutput Output;
        public bool Music => music && !Failed;
        public bool Chroma => parameters is EasyEffectParameters { Effect: EasyEffect.RazerConnect } && !Failed;
        public long Next = long.MaxValue;
        public bool Failed;
        private readonly Renderer renderer;
        private readonly EffectParameters parameters;
        private readonly bool music, animate;
        private readonly long start;
        private readonly Rgb[] pixels, strip;
        private readonly record struct Channel(int Offset, int Length, Point[] Points, ChannelCorrection Correction);
        private readonly Channel[] channels;
        private readonly int[] lengths;
        private Rgb? status;
        private static Rgb Color(RgbColor c) => new(c.R,c.G,c.B);
        public Scene(LightingRequest r, IRgbOutput output, long now)
        {
            Request = r;
            Output = output;
            start = now;
            parameters = r.Parameters;
            channels = new Channel[output.ChannelCount];
            lengths = new int[channels.Length];
            int offset = 0, count = 0;
            for (int i = 0; i < channels.Length; ++i)
            {
                var c = r.Channels.FirstOrDefault(ch => ch.Device == output.Key && ch.ChannelIndex == i);
                int n = c switch
                {
                    { Enabled: true } => c.Length,
                    null when parameters is EasyEffectParameters => output.DefaultLength(i),
                    _ => 0
                };
                lengths[i] = n;
                channels[i] = new(offset, n, c?.Points.Select(p => new Point(p.X,p.Y)).ToArray() ?? [],
                    new ChannelCorrection(c?.Gain ?? RgbGain.Identity, c?.ColorOrder ?? output.DefaultOrder));
                offset += output.Capacity(i);
                count += n;
            }
            if (offset != output.Count) throw new InvalidDataException("通道总容量不匹配。");
            pixels = new Rgb[output.Count];
            strip = parameters is EasyEffectParameters easy && count > 0
                ? new Rgb[Math.Min(easy.LedCount, lengths.Max())] : [];
            if (r.Temperature is { } temperature) SetTemperature(temperature.Initial.Celsius, temperature.Binding);
            if (count > 0)
            {
                (music, animate) = parameters switch
                {
                    EasyEffectParameters e => (e.Effect is EasyEffect.Music or EasyEffect.MusicA or EasyEffect.MusicC or EasyEffect.MusicD,
                        e.Effect > EasyEffect.Static && e.Effect != EasyEffect.StatusDisplay),
                    SpaceEffectParameters s => (s.Effect is SpaceEffect.Music or SpaceEffect.Music2 or SpaceEffect.Music3 or SpaceEffect.Music4,
                        s.Effect > SpaceEffect.Sleep)
                };
            }
            renderer = new Renderer(new(Color(parameters.Color), parameters.Brightness, parameters.Speed,
                parameters.Direction != 0, parameters.Sensitivity));
        }
        public void SetTemperature(double value, TemperatureBinding b)
        {
            status = new TemperatureScale(b.Minimum, b.Maximum, Color(b.LowColor), Color(b.NormalColor), Color(b.HighColor)).At(value);
        }
        private long packet=-1;
        public void RenderAudio(long now,ReadOnlySpan<float> ring,long available)
        {
            if (available == 0 || packet == available)
            {
                if (available == 0) packet=0;
                Schedule(now-start);
                return;
            }
            if (packet<0) packet=Math.Max(0,available-1);
            packet=Math.Max(packet,available-64);
            // Independent device frame rates share captured packets. Only the final frame goes to USB.
            do
            {
                if(packet<available) ++packet;
                int offset=(int)(Math.Max(0,packet-1)%64)*MusicPacket.Size;
                Render(now,ring.Slice(offset,MusicPacket.Size));
            } while(packet<available);
        }

        public void Render(long now, ReadOnlySpan<float> bands, ReadOnlySpan<Rgb> external = default)
        {
            long elapsed = now - start;
            long sampleTime = music && packet>=0 ? packet : elapsed;
            if (strip.Length != 0 && parameters is EasyEffectParameters easy)
                renderer.Render((Easy)easy.Effect, sampleTime, strip, bands, external, status);
            foreach (ref readonly var channel in channels.AsSpan())
            {
                int count = channel.Length;
                if (count == 0) continue;
                var span = pixels.AsSpan(channel.Offset, count);
                if (parameters is SpaceEffectParameters s)
                {
                    renderer.RenderPoints((Space)s.Effect, sampleTime, s.Width, s.Height, channel.Points, span, bands);
                }
                else
                {
                    for (int i=0;i<count;i+=strip.Length)
                        strip.AsSpan(0,Math.Min(count-i,strip.Length)).CopyTo(span[i..]);
                }
                channel.Correction.Apply(span);
            }
            Schedule(elapsed);
        }
        private void Schedule(long elapsed)
        {
            if (!animate) return;
            int fps = parameters.Fps;
            Next = start + (parameters is EasyEffectParameters { Effect: EasyEffect.Flicker } flicker
                ? Renderer.NextFlickerEdge(elapsed, flicker.Speed)
                : ((elapsed * fps / 1000 + 1) * 1000 + fps - 1) / fps);
        }
        public void Send(bool? gpuPerformanceMode = null)
        {
            // LED2/LED3 select physical slot zero after mapping, even for a multicolor frame.
            bool single = Output.Key.Family == DeviceFamily.GCard && (gpuPerformanceMode ?? Request.GpuPerformanceMode);
            Output.Submit(pixels, lengths, single);
        }
    }
}
