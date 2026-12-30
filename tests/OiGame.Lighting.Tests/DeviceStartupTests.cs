using OiGame.App;
using OiGame.Lighting;
using OiGame.Monitoring;

internal static class DeviceStartupTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Two independent gates keep the tests deterministic even on a slow build machine.
    private sealed class Provider : IMonitoringProvider
    {
        public string SourceName => "Startup test";
        public bool IsSynthetic => true;
        public TaskCompletionSource Started { get; } = Signal();
        public TaskCompletionSource InitializeGate { get; } = Signal();
        public TaskCompletionSource Sampling { get; } = Signal();
        public TaskCompletionSource SampleGate { get; } = Signal();
        public int Starts { get; private set; }
        public int Stops { get; private set; }
        public void Initialize()
        {
            Starts++;
            Started.TrySetResult();
            InitializeGate.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
        }
        public HardwareInventory ReadInventory() => HardwareInventory.Empty;
        public MonitoringSnapshot ReadSnapshot(HardwareInventory inventory)
        {
            Sampling.TrySetResult();
            SampleGate.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
            var now = DateTimeOffset.UtcNow;
            return new(now, SourceName, true, inventory,
                [new("cpu", "cpu.temperature", "CPU", "CPU", "Temperature", "°C", 53, "°C", 53, SampleQuality.Valid, now)],
                RawGroupCount: 1, RawSensorCount: 1);
        }
        public void Shutdown() => Stops++;
        public void Dispose() { }
    }

    public static async Task Run(Action<bool, string> check)
    {
        await EarlyLightingAsync(check);
        var provider = new Provider();
        await using var monitor = new MonitoringService(provider);
        var backend = new SimulatedLightingBackend();
        await using var lighting = new LightingCoordinator(backend);
        var submitted = Signal();
        var connection = DeviceStartup.ConnectAsync(monitor, () => lighting.InitializeAsync(),
            () => [new BasicLightingScene(lighting.Devices, new() { EasyEffect = new() { Type = "RazerConnect" } }).Request(false)],
            async (requests, sample) =>
            {
                if (sample != null || requests.Count != 1) throw new Exception("Unexpected Razer batch");
                await lighting.ApplyAsync(requests[0]);
                submitted.SetResult();
            }, default);
        try
        {
            await Task.WhenAll(provider.Started.Task, submitted.Task).WaitAsync(Timeout);
            check(backend.LastRequest?.Effect is GlobalLighting { Parameters.Effect: EasyEffect.RazerConnect } &&
                monitor.State == MonitoringState.Starting, "Razer reaches the lighting worker while Libre initialization is blocked");
        }
        finally { provider.InitializeGate.TrySetResult(); provider.SampleGate.TrySetResult(); }
        check((await connection.WaitAsync(Timeout)).RestoreError == null &&
            backend.CallLog.Count(c => c == "EasyCalc.Calc_Effects") == 1, "First reading does not restart Chroma");

        var mixed = new Provider();
        await using var slow = new MonitoringService(mixed);
        var temperature = new LightingRequest { Effect = new GlobalLighting(new() { Effect = EasyEffect.StatusDisplay }) };
        var device = new LightingRequest { Effect = new DeviceLighting(new()) };
        var spatial = new LightingRequest { Effect = new SpatialLighting(new()) };
        var batches = new List<(List<LightingRequest> Requests, MonitoringSnapshot? Sample)>();
        Task Submit(List<LightingRequest> requests, MonitoringSnapshot? sample)
        {
            batches.Add((requests, sample));
            return Task.CompletedTask;
        }
        var restoring = DeviceStartup.ConnectAsync(slow, () => Task.CompletedTask,
            () => [device, temperature, spatial], Submit, default);
        mixed.InitializeGate.SetResult();
        try
        {
            await mixed.Sampling.Task.WaitAsync(Timeout);
            check(batches.Count == 1 && batches[0].Sample == null &&
                batches[0].Requests.SequenceEqual([device, spatial]) && !restoring.IsCompleted,
                "Mixed scene restores device and spatial effects before the first sample");
        }
        finally { mixed.SampleGate.TrySetResult(); }
        var result = await restoring.WaitAsync(Timeout);
        check(result.RestoreError == null && batches.Count == 2 && batches[1].Requests.SequenceEqual([temperature]) &&
            batches[1].Sample == result.Sample && result.Sample.Find("cpu.temperature")?.Value == 53,
            "Only temperature waits and uses the fresh sample directly");

        batches.Clear();
        await DeviceStartup.ConnectAsync(monitor, () => Task.CompletedTask, null, Submit, default);
        check(batches.Count == 0, "Disabled automatic restore does not submit lighting");
        var error = new InvalidOperationException("Restore failure");
        var failed = await DeviceStartup.ConnectAsync(monitor, () => Task.CompletedTask, () => [device, temperature],
            (requests, sample) => sample == null ? throw error : Submit(requests, sample), default);
        check(failed.RestoreError == error && batches.Count == 1 && batches[0].Requests.SequenceEqual([temperature]) &&
            monitor.State == MonitoringState.Running, "Restore errors are reported separately from connection and later batches");

        var blocked = new Provider();
        await using var pending = new MonitoringService(blocked);
        using var shutdown = new CancellationTokenSource();
        batches.Clear();
        var canceled = DeviceStartup.ConnectAsync(pending, () => Task.CompletedTask, () => [device, temperature],
            Submit, shutdown.Token);
        await blocked.Started.Task.WaitAsync(Timeout);
        shutdown.Cancel();
        blocked.InitializeGate.SetResult();
        blocked.SampleGate.SetResult();
        try { await canceled.WaitAsync(Timeout); throw new Exception("Shutdown ignored"); }
        catch (OperationCanceledException) { check(batches.Count == 1 && batches[0].Sample == null, "Exit cancels deferred lighting"); }

        batches.Clear();
        var busy = new Provider();
        await using var uninterrupted = new MonitoringService(busy);
        var prepared = false;
        var early = false;
        var occupied = DeviceStartup.ConnectAsync(uninterrupted,
            () => Task.FromException(new LightingBusyException("iGameCenter.Service")),
            () => { prepared = true; return [device, temperature]; }, Submit, default,
            (_, sample) => { early = true; return sample; });
        busy.InitializeGate.SetResult();
        try
        {
            await busy.Sampling.Task.WaitAsync(Timeout);
            check(!occupied.IsCompleted && !prepared, "Lighting conflict still waits for the first usable monitoring sample");
        }
        finally { busy.SampleGate.TrySetResult(); }
        var partial = await occupied.WaitAsync(Timeout);
        check(partial.LightingConflict?.Owner == "iGameCenter.Service" && partial.RestoreError == null &&
            partial.Sample.Find("cpu.temperature")?.Value == 53 && uninterrupted.State == MonitoringState.Running,
            "A busy vendor service leaves CPU monitoring connected");
        check(!early && !prepared && batches.Count == 0, "A conflict never exposes lighting controls or restores scenes");
        var nextSample = Signal();
        uninterrupted.SnapshotAvailable += (_, s) =>
        {
            if (s.ObservedAtUtc > partial.Sample.ObservedAtUtc && s.Find("cpu.temperature")?.Value == 53)
                nextSample.TrySetResult();
        };
        foreach (var owner in new[] { "iGameCenter", "OiGame" })
        {
            var blockedAgain = await DeviceStartup.TryInitializeLightingAsync(() => throw new LightingBusyException(owner));
            check(blockedAgain?.Owner == owner, $"Retry preserves the blocking owner {owner}");
        }
        await using var recovered = new LightingCoordinator(new SimulatedLightingBackend());
        var retry = await DeviceStartup.TryInitializeLightingAsync(() => recovered.InitializeAsync());
        await nextSample.Task.WaitAsync(Timeout);
        check(retry == null && recovered.Devices.Count > 0 && busy.Starts == 1 && busy.Stops == 0,
            "Lighting reconnects without restarting or interrupting ongoing sampling");

        var noTemperature = new InvalidOperationException("No temperature");
        var retryScenes = new DeviceStartup.SceneRestore(
            (requests, sample) => requests.Any(r => r.UsesTemperature) ? throw noTemperature : Submit(requests, sample), default);
        await retryScenes.ApplyImmediateAsync(() => [temperature, device]);
        await retryScenes.ApplyTemperatureAsync(null);
        check(retryScenes.Error == noTemperature && batches.Count == 1 && batches[0].Requests.SequenceEqual([device]),
            "Missing temperature on retry leaves other restored scenes intact");
        batches.Clear();

        var both = new Provider();
        await using var unavailable = new MonitoringService(both);
        both.InitializeGate.SetException(new InvalidOperationException("Monitor unavailable"));
        try
        {
            await DeviceStartup.ConnectAsync(unavailable, () => throw new LightingBusyException("iGameCenter"),
                null, Submit, default).WaitAsync(Timeout);
            throw new Exception("Monitor fault hidden by lighting conflict");
        }
        catch (InvalidOperationException ex) when (ex.Message == "Monitor unavailable")
        { check(unavailable.State == MonitoringState.Faulted, "Lighting conflict does not hide a monitoring fault"); }

        var other = new Provider();
        await using var starting = new MonitoringService(other);
        var startup = DeviceStartup.ConnectAsync(starting, () => throw new InvalidOperationException("Lighting failure"),
            () => [device], Submit, default);
        await other.Started.Task.WaitAsync(Timeout);
        check(!startup.IsCompleted, "Lighting failure waits for the other worker before disconnect");
        other.InitializeGate.SetResult();
        other.SampleGate.SetResult();
        try { await startup.WaitAsync(Timeout); throw new Exception("Initialization failure ignored"); }
        catch (InvalidOperationException ex) when (ex.Message == "Lighting failure")
        { check(batches.Count == 0, "Failed lighting initialization cannot submit a scene"); }

        var broken = new Provider();
        await using var faulted = new MonitoringService(broken);
        var faultSeen = Signal();
        var lightingReady = Signal();
        faulted.SnapshotAvailable += (_, s) => { if (s.Error != null) faultSeen.TrySetResult(); };
        var connecting = DeviceStartup.ConnectAsync(faulted, () => lightingReady.Task, () => [device], Submit, default);
        broken.InitializeGate.SetException(new InvalidOperationException("Monitor failure"));
        await faultSeen.Task.WaitAsync(Timeout);
        check(!connecting.IsCompleted, "Monitor failure waits for outstanding lighting discovery");
        lightingReady.SetResult();
        try { await connecting.WaitAsync(Timeout); throw new Exception("Monitor failure ignored"); }
        catch (InvalidOperationException ex) when (ex.Message == "Monitor failure")
        { check(batches.Count == 0, "No late submission after monitor failure"); }
    }

    private static async Task EarlyLightingAsync(Action<bool, string> check)
    {
        var provider = new Provider();
        await using var monitor = new MonitoringService(provider);
        var backend = new SimulatedLightingBackend();
        await using var lighting = new LightingCoordinator(backend);
        var ready = Signal();
        var connection = DeviceStartup.ConnectAsync(monitor, () => lighting.InitializeAsync(), null,
            (_, _) => throw new Exception("Unexpected restore"), default,
            (_, sample) => { ready.TrySetResult(); return sample; });
        try
        {
            await Task.WhenAll(provider.Started.Task, ready.Task).WaitAsync(Timeout);
            var scene = new BasicLightingScene(lighting.Devices, new());
            var manual = await lighting.ApplyAsync(scene.Request(false)).WaitAsync(Timeout);
            check(manual.WasSubmitted && monitor.State == MonitoringState.Starting && !connection.IsCompleted,
                "Manual lighting works during monitor initialization even with restore disabled");
            provider.InitializeGate.SetResult();
            await provider.Sampling.Task.WaitAsync(Timeout);
            var off = await lighting.ApplyAsync(scene.Request(true)).WaitAsync(Timeout);
            check(off.WasSubmitted && !connection.IsCompleted && monitor.LastSnapshot == null,
                "Turning lights off does not wait for first sensor read");
        }
        finally { provider.InitializeGate.TrySetResult(); provider.SampleGate.TrySetResult(); }
        await connection.WaitAsync(Timeout);
        check(backend.LastRequest?.Effect is DeviceLighting { Parameters.Effect: EasyEffect.Sleep },
            "Sensor readiness preserves a manual power command");

        var next = new Provider();
        await using var slow = new MonitoringService(next);
        var gpu = lighting.Devices[0].Key;
        var other = lighting.Devices[1].Key;
        var temperature = new LightingRequest
        {
            DeviceKeys = [gpu, other],
            Channels = [new() { Device = gpu, ChannelIndex = 0 }, new() { Device = other, ChannelIndex = 0 }],
            Effect = new GlobalLighting(new() { Effect = EasyEffect.StatusDisplay })
        };
        var immediate = new LightingRequest { Effect = new SpatialLighting(new()) };
        var edited = new LightingRequest { DeviceKeys = [gpu], Effect = new DeviceLighting(new()) };
        var applying = Signal();
        var allowRestore = Signal();
        var editedEarly = Signal();
        var calls = new List<LightingRequest>();
        var restoring = DeviceStartup.ConnectAsync(slow, () => Task.CompletedTask, () => [immediate, temperature],
            async (requests, sample) =>
            {
                if (sample == null) { applying.SetResult(); await allowRestore.Task; }
                calls.AddRange(requests);
            }, default, (restore, sample) =>
            {
                restore.Supersede(edited);
                editedEarly.SetResult();
                return sample;
            });
        try
        {
            await applying.Task.WaitAsync(Timeout);
            check(!editedEarly.Task.IsCompleted, "No manual edits until immediate restore finishes");
            allowRestore.SetResult();
            await editedEarly.Task.WaitAsync(Timeout);
            check(calls.SequenceEqual([immediate]) && !restoring.IsCompleted, "Lighting opens before deferred temperature");
        }
        finally { allowRestore.TrySetResult(); next.InitializeGate.TrySetResult(); next.SampleGate.TrySetResult(); }
        await restoring.WaitAsync(Timeout);
        check(calls.Count == 2 && calls[1].UsesTemperature && calls[1].DeviceKeys.SequenceEqual([other]) &&
            calls[1].Channels.Single().Device == other, "Deferred temperature excludes manually controlled devices and channels");

        foreach (var (reason, cancel) in new (string, Action<DeviceStartup.SceneRestore>)[]
        {
            ("global effect", restore => restore.Supersede(new() { DeviceKeys = [gpu], Effect = new GlobalLighting(new()) })),
            ("deselection", restore => restore.KeepDevices(_ => false)),
            ("device refresh", restore => restore.CancelTemperature())
        })
        {
            var pending = new DeviceStartup.SceneRestore((_, _) => throw new Exception("Stale restore"), default);
            await pending.ApplyImmediateAsync(() => [temperature]);
            cancel(pending);
            await pending.ApplyTemperatureAsync(monitor.LastSnapshot);
            check(pending.Error == null, $"Pending temperature cannot undo a newer {reason}");
        }
    }
}
