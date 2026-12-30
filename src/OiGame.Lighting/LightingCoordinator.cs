using System.Collections.Concurrent;

namespace OiGame.Lighting;

/// <summary>One fixed thread owns all SDK operations, including initialization and teardown.</summary>
public sealed class LightingCoordinator : IAsyncDisposable, IDisposable
{
    private readonly ILightingBackend backend;
    private readonly BlockingCollection<Action> queue = new();
    private readonly Thread worker;
    private readonly object lifetime = new();
    private readonly Dictionary<DeviceKey, DeviceOwnership> owners = [];
    private IReadOnlyList<LightingDevice> devices = [];
    private volatile LightingRequest? applied;
    private volatile LightingRequest? temperatureRequest;
    public TemperatureBinding? ActiveTemperature => temperatureRequest?.Temperature?.Binding;
    private bool temperatureSleeping;
    private long generation;
    private bool ready, disposed;
    private Task? shutdown;
    public IReadOnlyList<LightingDevice> Devices => Volatile.Read(ref devices);
    // Session state only. Loading a profile is not proof that a request was submitted.
    public LightingRequest? LastSubmitted => applied;
    public bool IsSimulated => backend.IsSimulated;
    public event EventHandler<LightingApplyResult>? Applied;
    public LightingCoordinator(ILightingBackend backend)
    {
        this.backend = backend;
        worker = new Thread(RunWorker) { IsBackground = true, Name = "OiGame Lighting SDK" };
        worker.Start();
    }
    private void RunWorker()
    {
        while (!queue.IsCompleted)
        {
            int wait = ready && backend is ManagedLightingBackend managed ? managed.Pump() : Timeout.Infinite;
            if (queue.TryTake(out var action, wait)) action();
        }
    }
    public Task<IReadOnlyList<LightingDevice>> InitializeAsync(CancellationToken cancellationToken = default) =>
        Enqueue(() => ready ? Devices : Discover(queryIdentity: true), cancellationToken);

    private IReadOnlyList<LightingDevice> Discover(bool queryIdentity)
    {
        var found = backend.Initialize(++generation, queryIdentity);
        Volatile.Write(ref devices, Array.AsReadOnly(found.ToArray()));
        ready = true;
        return Devices;
    }

    public Task<IReadOnlyList<LightingDevice>> RefreshAsync(CancellationToken cancellationToken = default, bool queryIdentity = true) => Enqueue(() =>
    {
        ready = false;
        applied = null;
        ClearTemperature();
        owners.Clear();
        Volatile.Write(ref devices, Array.Empty<LightingDevice>());
        backend.Stop();
        return Discover(queryIdentity);
    }, cancellationToken);
    public Task<LightingApplyResult> ApplyAsync(LightingRequest request, CancellationToken cancellationToken = default)
    {
        // Copy caller-owned collections before crossing the queue boundary.
        var copy = request with { DeviceKeys = request.DeviceKeys.ToArray(), Channels = request.Channels.Select(c => c with { Points = c.Points.ToArray() }).ToArray() };
        return Enqueue(() =>
        {
            LightingApplyResult result;
            try
            {
                if (!ready) throw new ArgumentException("灯效后端尚未初始化。");
                LightingValidation.Validate(copy, Devices);
                if (copy.DeviceKeys.Any(k => owners.GetValueOrDefault(k) != DeviceOwnership.Application)) throw new LightingInputException(LightingIssue.InUse, "部分设备由外部应用或系统控制，请先归还给 OiGame。");
                backend.Apply(copy);
                applied = copy;
                if (copy.Effect is GlobalLighting)
                {
                    temperatureRequest = copy.UsesTemperature ? copy : null;
                    temperatureSleeping = false;
                }
                else RemoveTemperatureTargets(copy.DeviceKeys);
                result = Submitted("请求已提交，未通过硬件读回验证实际灯效。", "模拟场景已更新；未写入硬件。");
            }
            catch (ArgumentException ex) { result = Rejected(ex); }
            catch (Exception ex)
            {
                applied = null;
                ClearTemperature();
                result = new LightingApplyResult.Failed($"提交失败，部分设备可能已收到请求：{ex.Message}");
            }
            // A UI subscriber cannot tear down the native worker.
            try { Applied?.Invoke(this, result); } catch { }
            return result;
        }, cancellationToken);
    }

    private LightingApplyResult Submitted(string message, string? simulation = null) => backend.IsSimulated
        ? new LightingApplyResult.Simulated(simulation ?? message)
        : new LightingApplyResult.SubmittedUnverified(message);

    private static LightingApplyResult.Rejected Rejected(ArgumentException error) =>
        new(error.Message, error is LightingInputException input ? input.Issue : LightingIssue.None);

    public Task SetGpuPerformanceModeAsync(bool enabled, CancellationToken cancellationToken = default) =>
        Enqueue(() => { backend.SetGpuPerformanceMode(enabled); return true; }, cancellationToken);

    public Task<LightingApplyResult> SetOwnershipAsync(DeviceKey key, DeviceOwnership ownership, CancellationToken cancellationToken = default) =>
        Enqueue<LightingApplyResult>(() =>
        {
            try
            {
                if (!ready) throw new ArgumentException("灯效后端尚未初始化。");
                var device = Devices.SingleOrDefault(d => d.Key == key && d.HasStableIdentity) ?? throw new ArgumentException("设备不存在或 ID 不唯一。");
                var supported = ownership switch
                {
                    DeviceOwnership.Application => true,
                    DeviceOwnership.WindowsDynamicLighting => device.SupportsWindowsLighting,
                    DeviceOwnership.Via => key.Family == DeviceFamily.KeyBoard,
                    DeviceOwnership.ExternalControlBox => key.Family == DeviceFamily.ControlBox,
                    _ => throw new ArgumentException("未知所有权。")
                };
                if (!supported) throw new ArgumentException("该设备不支持此所有权模式。");
                backend.SetOwnership(key, ownership);
                owners[key] = ownership;
                RemoveTemperatureTargets([key]);
                applied = null;
                return Submitted(ownership == DeviceOwnership.Application ? "应用已取回控制权；请应用所需场景。" : "所有权请求已提交。");
            }
            catch (ArgumentException ex) { return Rejected(ex); }
            catch (Exception ex) { return new LightingApplyResult.Failed(ex.Message); }
        }, cancellationToken);

    public Task<LightingApplyResult> UpdateTemperatureAsync(TemperatureInput input, CancellationToken cancellationToken = default) =>
        Enqueue(() => UpdateTemperature(input), cancellationToken);

    private LightingApplyResult UpdateTemperature(TemperatureInput input)
    {
        if (temperatureRequest is not { Effect: GlobalLighting { Temperature.Binding: { } binding } global } scene)
            return new LightingApplyResult.Rejected("温度联动当前未启用。");
        try
        {
            LightingValidation.ValidateTemperature(input, binding, DateTimeOffset.UtcNow);
            if (temperatureSleeping)
            {
                backend.Apply(scene.WithTemperature(binding, input));
                temperatureSleeping = false;
                return Submitted("有效样本已恢复温度灯效。");
            }
            backend.SetTemperature(input, binding);
            return Submitted("温度样本已提交。");
        }
        catch (ArgumentException ex)
        {
            if (!binding.SleepOnStale || input.SensorKey != binding.SensorKey)
                return new LightingApplyResult.Rejected($"{ex.Message} 保持最后提交的温度。");
            if (!temperatureSleeping)
            {
                try
                {
                    backend.Apply(scene with { Effect = new GlobalLighting(global.Parameters with { Effect = EasyEffect.Sleep }) });
                    temperatureSleeping = true;
                }
                catch (Exception fallbackError) { return new LightingApplyResult.Failed($"过期回退失败：{fallbackError.Message}"); }
            }
            return Submitted($"{ex.Message} 已使用 Sleep 回退，等待有效样本。");
        }
        catch (Exception ex) { return new LightingApplyResult.Failed(ex.Message); }
    }

    // Keep only the targets still owned by this scene, including during a stale-sample fallback.
    private void RemoveTemperatureTargets(IReadOnlyList<DeviceKey> keys)
    {
        if (temperatureRequest is not { } scene || !scene.DeviceKeys.Any(keys.Contains)) return;
        var remaining = scene.DeviceKeys.Except(keys).ToArray();
        if (remaining.Length == 0) { ClearTemperature(); return; }
        temperatureRequest = scene with
        {
            DeviceKeys = remaining,
            Channels = scene.Channels.Where(c => remaining.Contains(c.Device)).ToArray()
        };
    }

    private void ClearTemperature() { temperatureRequest = null; temperatureSleeping = false; }
    public Task SuspendAsync() => Enqueue(() => { ready = false; applied = null; ClearTemperature(); backend.Stop(); Volatile.Write(ref devices, Array.Empty<LightingDevice>()); return true; });
    private Task<T> Enqueue<T>(Func<T> operation, CancellationToken token = default)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (lifetime)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            queue.Add(() => { try { token.ThrowIfCancellationRequested(); completion.TrySetResult(operation()); } catch (OperationCanceledException) { completion.TrySetCanceled(token); } catch (Exception ex) { completion.TrySetException(ex); } });
        }
        return completion.Task;
    }
    public ValueTask DisposeAsync()
    {
        lock (lifetime)
        {
            if (shutdown != null) return new(shutdown);
            disposed = true;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            queue.Add(() => { try { ready = false; applied = null; ClearTemperature(); backend.Dispose(); done.SetResult(); } catch (Exception ex) { done.SetException(ex); } });
            queue.CompleteAdding();
            shutdown = FinishShutdownAsync(done.Task);
            return new(shutdown);
        }
    }
    private async Task FinishShutdownAsync(Task done)
    {
        try { await done.ConfigureAwait(false); }
        finally { await Task.Run(worker.Join).ConfigureAwait(false); queue.Dispose(); }
    }
    public void Dispose()
    {
        if (Thread.CurrentThread == worker) throw new InvalidOperationException("请在 SDK 工作线程外释放灯效宿主。");
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
