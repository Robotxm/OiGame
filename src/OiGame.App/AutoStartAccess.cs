namespace OiGame.App;

// Only Task Scheduler operations need to wait for each other, including the startup migration.
internal sealed class AutoStartAccess(Func<AutoStartState> read, Action<bool> setEnabled, Action upgradeLegacyTask)
{
    private readonly object gate = new();
    private Task tail = Task.CompletedTask;

    public Task<AutoStartState> ReadAsync() => Enqueue(read);
    public Task SetEnabledAsync(bool enabled) => Enqueue(() => setEnabled(enabled));
    public Task UpgradeLegacyTaskAsync() => Enqueue(upgradeLegacyTask);

    // A failed operation reports to its caller. It must not block later requests or shutdown.
    public Task DrainAsync() => Enqueue(static () => { });

    private Task Enqueue(Action action) => Enqueue(() => { action(); return true; });

    private Task<T> Enqueue<T>(Func<T> action)
    {
        lock (gate)
        {
            var next = tail.ContinueWith(_ => action(), TaskScheduler.Default);
            tail = next;
            return next;
        }
    }
}
