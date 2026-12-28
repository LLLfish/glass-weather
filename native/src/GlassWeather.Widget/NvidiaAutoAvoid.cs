using GlassWeather.Core;

namespace GlassWeather.Widget;

// NVIDIA's MCP server rate-limits status calls (roughly fifteen calls a minute), so it cannot be polled twice a second.
// The Overlay settings file changes at the moment either background capture switch flips and wakes this monitor at once.
// MCP is read on a local change, at enable, and as a low-frequency authority/heartbeat; its retryAfter is obeyed.
internal sealed class NvidiaAutoAvoid : IDisposable
{
    private const int McpHeartbeatMs = 15000;
    private const int LocalRetryMs = 100;
    private const int MaxLocalRetries = 5;
    private readonly WidgetWindow window;
    private readonly Action<string> log;
    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim wake = new(0);
    private readonly Task loop;
    private readonly NvidiaAutoHideLatch latch = new();
    private volatile bool enabled;
    private string? reported;

    public NvidiaAutoAvoid(WidgetWindow window, Action<string> log)
    {
        this.window = window;
        this.log = log;
        loop = Task.Run(RunAsync);
    }

    public void Configure(bool on)
    {
        if (enabled == on) return;
        enabled = on;
        wake.Release();
    }

    private void Report(string? message)
    {
        if (message == reported) return;
        reported = message;
        if (message != null) log(message);
    }

    private void WakeFromWatcher()
    {
        try { if (!stop.IsCancellationRequested) wake.Release(); }
        catch (ObjectDisposedException) { }
    }

    private FileSystemWatcher? WatchSettings()
    {
        try
        {
            var path = NvidiaOverlaySettings.FilePath;
            var dir = Path.GetDirectoryName(path);
            if (dir == null || !Directory.Exists(dir)) return null;
            var watcher = new FileSystemWatcher(dir, Path.GetFileName(path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
            };
            FileSystemEventHandler changed = (_, _) => WakeFromWatcher();
            watcher.Changed += changed;
            watcher.Created += changed;
            watcher.Renamed += (_, _) => WakeFromWatcher();
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            log("NVIDIA auto-hide: settings watch unavailable (" + ex.GetType().Name + ")");
            return null;
        }
    }

    private async Task RunAsync()
    {
        using var client = new NvidiaOverlayClient();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (!enabled)
                {
                    if (latch.Hidden)
                    {
                        latch.Reset();
                        window.SetAutoAvoidHidden(false);
                    }
                    Report(null);
                    await wake.WaitAsync(stop.Token).ConfigureAwait(false);
                    continue;
                }

                try { await WatchAsync(client, stop.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    log("NVIDIA auto-hide monitor restarted: " + ex.GetType().Name);
                    await Task.Delay(1000, stop.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            if (latch.Hidden)
            {
                latch.Reset();
                window.SetAutoAvoidHidden(false);
            }
        }
    }

    private async Task WatchAsync(NvidiaOverlayClient client, CancellationToken token)
    {
        using var watcher = WatchSettings();
        NvidiaOverlayState? lastLocal = null;
        long nextMcp = 0;
        var verifyMcp = true;
        var localRetries = 0;
        long retryLocalAt = 0;
        while (enabled && !token.IsCancellationRequested)
        {
            long now = Environment.TickCount64;
            var local = NvidiaOverlaySettings.ReadFile(NvidiaOverlaySettings.FilePath);
            if (local is { } localState)
            {
                localRetries = 0;
                retryLocalAt = 0;
                if (lastLocal != localState)
                {
                    lastLocal = localState;
                    Apply(localState, "NVIDIA Overlay settings");
                    verifyMcp = true;
                }
            }
            else
            {
                lastLocal = null;
                if (File.Exists(NvidiaOverlaySettings.FilePath) && localRetries < MaxLocalRetries)
                {
                    localRetries++;
                    retryLocalAt = now + LocalRetryMs;
                }
                else retryLocalAt = 0;
            }

            now = Environment.TickCount64;
            if (verifyMcp || now >= nextMcp)
            {
                var mcp = await client.ReadAsync(token).ConfigureAwait(false);
                if (!enabled) break;
                now = Environment.TickCount64;
                if (mcp is { } confirmed)
                {
                    Apply(confirmed, "MCP");
                    nextMcp = now + McpHeartbeatMs;
                }
                else
                {
                    var retry = client.RetryAfter ?? TimeSpan.FromMilliseconds(McpHeartbeatMs);
                    nextMcp = now + (long)Math.Ceiling(retry.TotalMilliseconds) + 500;
                    Report("NVIDIA auto-hide: MCP unavailable or rate-limited; local status remains active");
                }
                verifyMcp = false;
            }

            now = Environment.TickCount64;
            long nextLocal = retryLocalAt > now ? retryLocalAt : long.MaxValue;
            long next = Math.Min(nextMcp, nextLocal);
            int waitMs = next == long.MaxValue ? McpHeartbeatMs : (int)Math.Clamp(next - now, 0, McpHeartbeatMs);
            if (await wake.WaitAsync(waitMs, token).ConfigureAwait(false)) localRetries = 0;
        }
    }

    private void Apply(NvidiaOverlayState state, string source)
    {
        var wasHidden = latch.Hidden;
        var hide = latch.Update(state);
        window.SetAutoAvoidHidden(hide);
        if (hide) Report($"NVIDIA auto-hide: capture active ({source}); card hidden");
        else if (wasHidden) Report($"NVIDIA auto-hide: inactive ({source}); card shown");
        else Report($"NVIDIA auto-hide: monitoring ({source}); card shown");
    }

    public void Dispose()
    {
        stop.Cancel();
        wake.Release();
        try { loop.GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        wake.Dispose();
        stop.Dispose();
    }
}
