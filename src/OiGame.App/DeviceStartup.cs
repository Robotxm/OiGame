using OiGame.Lighting;
using OiGame.Monitoring;

namespace OiGame.App;

internal static class DeviceStartup
{
    internal sealed record Result(MonitoringSnapshot Sample, Exception? RestoreError, LightingBusyException? LightingConflict);

    // Only a busy lighting backend is optional. Never swallow monitor failures,
    // cancellation or unexpected initialization errors.
    internal static async Task<LightingBusyException?> TryInitializeLightingAsync(Func<Task> initialize)
    {
        try { await initialize(); return null; }
        catch (LightingBusyException conflict) { return conflict; }
    }

    // Both services already have dedicated workers. Keep the continuations on the
    // caller's context so the window can safely prepare and submit its profile.
    internal static async Task<Result> ConnectAsync(
        MonitoringService monitor, Func<Task> initializeLighting,
        Func<List<LightingRequest>>? prepare,
        Func<List<LightingRequest>, MonitoringSnapshot?, Task> apply,
        CancellationToken shutdown,
        Func<SceneRestore, Task, Task>? whileWaitingForSensors = null)
    {
        shutdown.ThrowIfCancellationRequested();
        var restore = new SceneRestore(apply, shutdown);
        LightingBusyException? conflict = null;
        var monitoring = monitor.StartAsync();

        async Task<MonitoringSnapshot> FirstSampleAsync()
        {
            await monitoring;
            shutdown.ThrowIfCancellationRequested();
            return await monitor.WaitForValidSnapshotAsync(TimeSpan.FromSeconds(20), shutdown);
        }

        async Task<MonitoringSnapshot> ConnectDevicesAsync()
        {
            conflict = await TryInitializeLightingAsync(initializeLighting);
            shutdown.ThrowIfCancellationRequested();
            // A failed monitor publishes its fault before StartAsync finishes unwinding.
            bool CanUseLighting() => conflict == null && monitor.State is MonitoringState.Starting or MonitoringState.Running;
            if (prepare != null && CanUseLighting()) await restore.ApplyImmediateAsync(prepare);
            shutdown.ThrowIfCancellationRequested();
            var sample = FirstSampleAsync();
            if (whileWaitingForSensors != null && !sample.IsCompleted && CanUseLighting())
                await whileWaitingForSensors(restore, sample);
            return await sample;
        }

        // Join even on failure. Disconnect must never dispose a worker mid-startup.
        var connection = ConnectDevicesAsync();
        await Task.WhenAll(monitoring, connection);
        shutdown.ThrowIfCancellationRequested();
        var sample = await connection;
        // SnapshotAvailable is dispatched to the UI independently and may still be queued.
        await restore.ApplyTemperatureAsync(sample);
        return new(sample, restore.Error, conflict);
    }

    // A retry needs the same split as startup: a missing temperature must never
    // prevent unrelated devices from recovering their previously selected scenes.
    internal sealed class SceneRestore(Func<List<LightingRequest>, MonitoringSnapshot?, Task> apply, CancellationToken shutdown)
    {
        private readonly List<LightingRequest> temperature = [];
        internal Exception? Error { get; private set; }
        internal void CancelTemperature() => temperature.Clear();

        // A manual global effect replaces the shared calculator. Independent and
        // spatial edits only supersede the selected devices in a pending restore.
        internal void Supersede(LightingRequest manual)
        {
            if (manual.Effect is GlobalLighting) CancelTemperature();
            else KeepDevices(key => !manual.DeviceKeys.Contains(key));
        }

        internal void KeepDevices(Func<DeviceKey, bool> include)
        {
            for (var i = temperature.Count - 1; i >= 0; i--)
            {
                var request = temperature[i];
                var keys = request.DeviceKeys.Where(include).ToArray();
                if (keys.Length == 0) temperature.RemoveAt(i);
                else if (keys.Length != request.DeviceKeys.Count)
                    temperature[i] = request with
                    {
                        DeviceKeys = keys,
                        Channels = request.Channels.Where(c => keys.Contains(c.Device)).ToArray()
                    };
            }
        }

        internal async Task ApplyImmediateAsync(Func<List<LightingRequest>> prepare)
        {
            shutdown.ThrowIfCancellationRequested();
            try
            {
                List<LightingRequest> immediate = [];
                foreach (var request in prepare())
                    (request.UsesTemperature ? temperature : immediate).Add(request);
                if (immediate.Count != 0) await apply(immediate, null);
            }
            catch (Exception ex) when (!shutdown.IsCancellationRequested) { Error = ex; }
        }

        internal async Task ApplyTemperatureAsync(MonitoringSnapshot? sample)
        {
            shutdown.ThrowIfCancellationRequested();
            if (temperature.Count == 0) return;
            // The UI can change its selection while the backend is submitting.
            // Keep the batch being validated/submitted immutable for that operation.
            var batch = new List<LightingRequest>(temperature);
            temperature.Clear();
            try { await apply(batch, sample); }
            catch (Exception ex) when (!shutdown.IsCancellationRequested)
            {
                Error = Error == null ? ex : new AggregateException(Error, ex);
            }
        }
    }
}
