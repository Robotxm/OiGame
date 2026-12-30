using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace OiGame.Monitoring;

[Flags]
public enum NotebookFields
{
    None = 0, CpuTemperature = 1, GpuTemperature = 2, CpuFanSpeed = 4, GpuFanSpeed = 8,
    MemoryUsage = 16, CpuUsage = 32, GpuUsage = 64
}

/// <summary>Implement with verified OEM getters only. Never initialize NotebookManager, which applies hardware settings.</summary>
public interface INotebookReadings
{
    NotebookFields SupportedFields { get; }
    void Refresh();
    double? Read(NotebookFields field);
}

public static class NotebookSampler
{
    public static IReadOnlyList<SensorSample> Sample(INotebookReadings source, NotebookFields requested, DateTimeOffset timestamp)
    {
        var selected = requested & source.SupportedFields;
        if (selected != NotebookFields.None) source.Refresh();
        var result = new List<SensorSample>();
        foreach (var field in Enum.GetValues<NotebookFields>().Where(f => f != NotebookFields.None && requested.HasFlag(f)))
        {
            var (device, metric, unit) = field switch
            {
                NotebookFields.CpuTemperature => ("cpu:0", "cpu.temperature", "degC"),
                NotebookFields.GpuTemperature => ("gpu:0", "gpu.temperature", "degC"),
                NotebookFields.CpuFanSpeed => ("cpu:0", "cpu.fan", "rpm"),
                NotebookFields.GpuFanSpeed => ("gpu:0", "gpu.fan", "rpm"),
                NotebookFields.MemoryUsage => ("memory:0", "memory.usage", "percent"),
                NotebookFields.CpuUsage => ("cpu:0", "cpu.usage", "percent"),
                _ => ("gpu:0", "gpu.usage", "percent")
            };
            double? value = null;
            var quality = SampleQuality.Unsupported;
            if (selected.HasFlag(field))
            {
                try
                {
                    value = source.Read(field);
                    quality = value.HasValue ? SampleQuality.Valid : SampleQuality.Missing;
                    if (value.HasValue && (!double.IsFinite(value.Value) || value < 0 || (unit == "percent" && value > 100)))
                    { value = null; quality = SampleQuality.Error; }
                }
                catch { quality = SampleQuality.Error; }
            }
            result.Add(new(device, metric, field.ToString(), "OEM", field.ToString(), unit, value, unit, value, quality, timestamp));
        }
        return result.AsReadOnly();
    }
}

public sealed record FramerateSample(int ProcessId, double? FramesPerSecond, double? FrameTimeSeconds,
    SampleQuality Quality, DateTimeOffset ObservedAtUtc);

/// <summary>Legacy 22-column adapter from the analyzed PresentMon wrapper; timestamps at column 8 are milliseconds.</summary>
public sealed class FramerateAccumulator
{
    private readonly object gate = new();
    private readonly Queue<double> times = new();
    private int processId;
    private nint window;
    private DateTimeOffset lastFrame;
    private int pidColumn = 1, timeColumn = 8;
    private bool legacy = true;
    public void SetForeground(int pid, nint windowHandle)
    {
        lock (gate)
        {
            if (pid != processId || windowHandle != window) { times.Clear(); lastFrame = default; }
            processId = pid; window = windowHandle;
        }
    }
    // A caller with a captured/verified header can specify exactly which column has millisecond timestamps.
    public void SetHeader(string csv, string processIdName, string timestampMillisecondsName)
    {
        var fields = ParseCsv(csv);
        var pid = Array.FindIndex(fields, f => f.Equals(processIdName, StringComparison.OrdinalIgnoreCase));
        var time = Array.FindIndex(fields, f => f.Equals(timestampMillisecondsName, StringComparison.OrdinalIgnoreCase));
        if (pid < 0 || time < 0 || pid == time) throw new FormatException("PresentMon 表头缺少已声明的 PID 或毫秒时间戳列。");
        lock (gate) { pidColumn = pid; timeColumn = time; legacy = false; times.Clear(); lastFrame = default; }
    }
    public bool AddCsv(string csv, DateTimeOffset receivedAt)
    {
        string[] fields;
        try { fields = ParseCsv(csv); } catch (FormatException) { return false; }
        lock (gate)
        {
            if ((legacy && fields.Length != 22) || fields.Length <= Math.Max(pidColumn, timeColumn) || processId <= 0 ||
                !int.TryParse(fields[pidColumn], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) || pid != processId ||
                !double.TryParse(fields[timeColumn], NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) || !double.IsFinite(ms) || ms < 0)
                return false;
            var time = ms / 1000;
            if (times.Count > 0 && time <= times.Last()) return false;
            // Discard old frames after a stall; do not average a resumed stream with an obsolete window.
            if (lastFrame != default && receivedAt - lastFrame > TimeSpan.FromSeconds(3)) times.Clear();
            while (times.Count >= 129) times.Dequeue();
            times.Enqueue(time); lastFrame = receivedAt; return true;
        }
    }
    public FramerateSample GetSample(DateTimeOffset now, TimeSpan? staleAfter = null)
    {
        lock (gate)
        {
            var quality = times.Count < 2 ? SampleQuality.Missing : now - lastFrame > (staleAfter ?? TimeSpan.FromSeconds(3)) ? SampleQuality.Stale : SampleQuality.Valid;
            if (times.Count < 2) return new(processId, null, null, quality, lastFrame);
            var frameTime = (times.Last() - times.Peek()) / (times.Count - 1);
            return new(processId, Math.Round(1 / frameTime), frameTime, quality, lastFrame);
        }
    }
    public static string[] ParseCsv(string line)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"') { field.Append('"'); i++; }
                else quoted = !quoted;
            }
            else if (c == ',' && !quoted) { fields.Add(field.ToString()); field.Clear(); }
            else field.Append(c);
        }
        if (quoted) throw new FormatException("CSV 引号未闭合。");
        fields.Add(field.ToString()); return fields.ToArray();
    }
}

/// <summary>Optional owned process. StartAsync is an explicit opt-in; never stops any external ETW session.</summary>
public sealed class PresentMonProvider : IAsyncDisposable
{
    private const string ExpectedHash = "690533cf5c2591ef571a3037aa4c205c8e75860ef3f56927bf3a98acf7198485";
    private Process? process;
    private Task? stdout, stderr;
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private volatile bool running;
    public FramerateAccumulator Frames { get; } = new();
    public string? LastError { get; private set; }
    public FramerateSample GetSample(DateTimeOffset now)
    {
        var sample = Frames.GetSample(now);
        return running ? sample : sample with { FramesPerSecond = null, FrameTimeSeconds = null,
            Quality = LastError == null ? SampleQuality.Unsupported : SampleQuality.Error };
    }
    public async Task StartAsync(string executable)
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (process != null) throw new InvalidOperationException("PresentMon 已启动；请先停止旧会话。");
            if (!Path.IsPathFullyQualified(executable)) throw new ArgumentException("需要 PresentMon 绝对路径。");
            OiGame.Sdk.SdkCatalog.VerifyFile(executable, ExpectedHash);
            var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            info.ArgumentList.Add("-session_name"); info.ArgumentList.Add("OiGame_" + Guid.NewGuid().ToString("N"));
            info.ArgumentList.Add("-output_stdout"); info.ArgumentList.Add("-qpc_time_ms");
            process = Process.Start(info) ?? throw new InvalidOperationException("PresentMon 启动失败。");
            running = true;
            var owned = process;
            LastError = null;
            stdout = Task.Run(async () =>
            {
                while (await owned.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line) Frames.AddCsv(line, DateTimeOffset.UtcNow);
                await owned.WaitForExitAsync().ConfigureAwait(false);
                running = false;
                LastError = $"PresentMon 已退出（代码 {owned.ExitCode}）。";
            });
            stderr = Task.Run(async () => { while (await owned.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line) LastError = line.Length > 2048 ? line[..2048] : line; });
        }
        finally { lifecycle.Release(); }
    }
    public async Task StopAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (process == null) return;
            running = false;
            if (!process.HasExited) process.Kill(); // only the exact Process owned by this provider
            await Task.WhenAll(stdout!, stderr!).ConfigureAwait(false);
            process.Dispose(); process = null;
        }
        finally { lifecycle.Release(); }
    }
    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
