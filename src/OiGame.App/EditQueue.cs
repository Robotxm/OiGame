namespace OiGame.App;

// UI thread only. The current page owns the pending edit until navigation drains it.
internal sealed class EditQueue
{
    private Func<Task>? pending;
    private long due;
    private bool running;
    private CancellationTokenSource? delay;
    internal Task Idle { get; private set; } = Task.CompletedTask;

    public Task FlushAsync()
    {
        due = 0;
        delay?.Cancel();
        return Idle;
    }

    public void Schedule(Func<Task> submit, bool immediate = false)
    {
        pending = submit;
        due = Environment.TickCount64 + (immediate ? 0 : 500);
        if (immediate) delay?.Cancel();
        if (!running) Idle = DrainAsync();
    }

    private async Task DrainAsync()
    {
        running = true;
        try
        {
            while (pending != null)
            {
                var remaining = due - Environment.TickCount64;
                if (remaining > 0)
                {
                    using var wait = new CancellationTokenSource();
                    delay = wait;
                    try { await Task.Delay((int)remaining, wait.Token); }
                    catch (OperationCanceledException) when (wait.IsCancellationRequested) { }
                    finally { delay = null; }
                    continue;
                }
                var submit = pending;
                pending = null;
                await submit();
            }
        }
        finally { running = false; }
    }
}
