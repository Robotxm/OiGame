using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;

namespace OiGame.Monitoring;

public sealed class MonitoringService : IAsyncDisposable
{
    private readonly IMonitoringProvider provider;
    private readonly MonitoringOptions options;
    private readonly DedicatedWorker worker;
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly Channel<(MonitoringSnapshot Snapshot, bool Preview)> notifications =
        Channel.CreateBounded<(MonitoringSnapshot, bool)>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Task notificationTask;
    private CancellationTokenSource? stop;
    private Task? samplingTask;
    private Task? freshnessTask;
    private MonitoringSnapshot? last;
    private volatile MonitoringState state;
    public MonitoringState State => state;
    public HardwareInventory Inventory { get; private set; } = HardwareInventory.Empty;
    public MonitoringSnapshot? LastSnapshot
    {
        get
        {
            var snapshot = Volatile.Read(ref last);
            return snapshot != null && DateTimeOffset.UtcNow - snapshot.ObservedAtUtc > options.StaleAfter
                ? snapshot.AsStale() : snapshot;
        }
    }
    /// <summary>Display-only readings during discovery. Never used for readiness or LastSnapshot.</summary>
    public event EventHandler<MonitoringSnapshot>? StartupReadingsAvailable;
    public event EventHandler<MonitoringSnapshot>? SnapshotAvailable;
    /// <summary>Connection readiness requires a fresh, usable reading, not just a successful Init.</summary>
    public async Task<MonitoringSnapshot> WaitForValidSnapshotAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var completion = new TaskCompletionSource<MonitoringSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Inspect(object? sender, MonitoringSnapshot snapshot)
        {
            if (state == MonitoringState.Running && !snapshot.IsStale && snapshot.Error == null &&
                snapshot.RawSensorCount > 0 && snapshot.ValidMetricCount > 0 &&
                DateTimeOffset.UtcNow - snapshot.ObservedAtUtc <= options.StaleAfter)
                completion.TrySetResult(snapshot);
        }
        SnapshotAvailable += Inspect;
        try
        {
            // Subscribe before reading LastSnapshot so a first sample cannot be missed.
            if (LastSnapshot is { } current) Inspect(this, current);
            return await completion.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException("监控会话已打开，但未在限定时间内收到有效传感器读数。" +
                (LastSnapshot?.Error is { } error ? " " + error : " 请查看诊断日志后重试。"), ex);
        }
        finally { SnapshotAvailable -= Inspect; }
    }
    public MonitoringService(IMonitoringProvider provider, MonitoringOptions? options = null)
    {
        this.provider = provider;
        this.options = options ?? new();
        this.options.Validate();
        worker = new DedicatedWorker();
        notificationTask = DispatchAsync();
    }
    public async Task StartAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(state == MonitoringState.Disposed, this);
            if (state == MonitoringState.Running) return;
            state = MonitoringState.Starting;
            try
            {
                Inventory = await worker.InvokeAsync(() =>
                {
                    provider.Initialize(StartupReadingsAvailable == null ? null : Preview);
                    return provider.ReadInventory();
                }).ConfigureAwait(false);
                Volatile.Write(ref last, null);
                stop = new CancellationTokenSource();
                state = MonitoringState.Running;
                samplingTask = SampleLoopAsync(stop.Token);
                freshnessTask = FreshnessLoopAsync(stop.Token);
            }
            catch (Exception ex)
            {
                try { await worker.InvokeAsync(provider.Shutdown).ConfigureAwait(false); }
                catch (Exception cleanup) { ex = new AggregateException(ex, cleanup); }
                state = MonitoringState.Faulted;
                Publish(new(DateTimeOffset.UtcNow, provider.SourceName, provider.IsSynthetic, Inventory, [], ex.Message));
                throw;
            }
        }
        finally { lifecycle.Release(); }
    }
    public Task ResumeAsync() => StartAsync();
    public Task StopAsync() => StopCoreAsync(false);
    public Task SuspendAsync() => StopCoreAsync(true);
    private async Task StopCoreAsync(bool suspended)
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (state == MonitoringState.Disposed) return;
            await StopUnderLockAsync(suspended).ConfigureAwait(false);
        }
        finally { lifecycle.Release(); }
    }
    private async Task StopUnderLockAsync(bool suspended)
    {
        state = MonitoringState.Stopping;
        stop?.Cancel();
        if (samplingTask != null) await samplingTask.ConfigureAwait(false);
        if (freshnessTask != null) await freshnessTask.ConfigureAwait(false);
        samplingTask = freshnessTask = null;
        try { await worker.InvokeAsync(provider.Shutdown).ConfigureAwait(false); }
        catch
        {
            state = MonitoringState.Faulted;
            if (last != null) Publish(last.AsStale("硬件会话释放失败。"));
            throw;
        }
        finally { stop?.Dispose(); stop = null; }
        state = suspended ? MonitoringState.Suspended : MonitoringState.Stopped;
        if (last != null) Publish(last.AsStale());
    }
    private async Task SampleLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                var snapshot = await worker.InvokeAsync(() => provider.ReadSnapshot(Inventory)).ConfigureAwait(false);
                if (!token.IsCancellationRequested)
                {
                    Inventory = snapshot.Inventory;
                    Publish(snapshot);
                }
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                    Publish(last?.AsStale(ex.Message) ?? new(DateTimeOffset.UtcNow, provider.SourceName, provider.IsSynthetic, Inventory, [], ex.Message));
            }
            var elapsed = Stopwatch.GetElapsedTime(started);
            // Wait for the next future interval, skipping missed ticks rather than queuing calls.
            var remainder = options.Interval - TimeSpan.FromTicks(elapsed.Ticks % options.Interval.Ticks);
            try { await Task.Delay(remainder, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
        }
    }
    private async Task FreshnessLoopAsync(CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                var snapshot = Volatile.Read(ref last);
                if (snapshot != null && DateTimeOffset.UtcNow - snapshot.ObservedAtUtc > options.StaleAfter &&
                    snapshot.Sensors.Any(s => s.Quality == SampleQuality.Valid))
                {
                    var stale = snapshot.AsStale();
                    if (ReferenceEquals(Interlocked.CompareExchange(ref last, stale, snapshot), snapshot))
                        notifications.Writer.TryWrite((stale, false));
                }
            }
        }
        catch (OperationCanceledException) { }
    }
    private void Preview(MonitoringSnapshot snapshot)
    {
        if (state == MonitoringState.Starting && !snapshot.IsStale && snapshot.Error == null && snapshot.ValidMetricCount > 0)
            notifications.Writer.TryWrite((snapshot, true));
    }
    private void Publish(MonitoringSnapshot snapshot)
    {
        Volatile.Write(ref last, snapshot);
        notifications.Writer.TryWrite((snapshot, false));
    }
    private async Task DispatchAsync()
    {
        await foreach (var (snapshot, preview) in notifications.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            var subscribers = (preview ? StartupReadingsAvailable : SnapshotAvailable)?.GetInvocationList() ?? [];
            foreach (var subscriber in subscribers)
            {
                try { ((EventHandler<MonitoringSnapshot>)subscriber)(this, snapshot); }
                catch (Exception ex) { Trace.TraceWarning("Monitoring subscriber failed: {0}", ex.Message); }
            }
        }
    }
    public async ValueTask DisposeAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (state == MonitoringState.Disposed) return;
            try
            {
                await StopUnderLockAsync(false).ConfigureAwait(false);
                await worker.InvokeAsync(provider.Dispose).ConfigureAwait(false);
            }
            finally
            {
                state = MonitoringState.Disposed;
                worker.Dispose();
                notifications.Writer.TryComplete();
            }
        }
        finally { lifecycle.Release(); }
        await notificationTask.ConfigureAwait(false);
    }

    private sealed class DedicatedWorker : IDisposable
    {
        private readonly BlockingCollection<Action> queue = new();
        private readonly Thread thread;
        public DedicatedWorker()
        {
            thread = new Thread(() => { foreach (var action in queue.GetConsumingEnumerable()) action(); })
            { IsBackground = true, Name = "OiGame monitoring native owner" };
            thread.Start();
        }
        public Task InvokeAsync(Action action) => InvokeAsync(() => { action(); return true; });
        public Task<T> InvokeAsync<T>(Func<T> action)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                queue.Add(() => { try { completion.SetResult(action()); } catch (Exception ex) { completion.SetException(ex); } });
            }
            catch (InvalidOperationException) { completion.SetException(new ObjectDisposedException(nameof(DedicatedWorker))); }
            return completion.Task;
        }
        public void Dispose() { queue.CompleteAdding(); thread.Join(); queue.Dispose(); }
    }
}
