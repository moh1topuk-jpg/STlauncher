using System.Diagnostics;

namespace STlauncher.Core.Server;

/// <summary>Starts the first request during the splash. Only one extra attempt is allowed.</summary>
public sealed class ServerStatusProbe
{
    private static readonly TimeSpan SlowResponse = TimeSpan.FromMilliseconds(1600);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(600);
    private static readonly TimeSpan RetryTimeout = TimeSpan.FromSeconds(3);
    private readonly Func<string, int, CancellationToken, Task<ServerStatus?>>? _ping;
    private readonly Action<string>? _log;
    private Pending? _pending;

    private sealed record Pending(string Host, int Port, long Started, CancellationTokenSource Stop, Task<ServerStatus?> Result);

    public ServerStatusProbe(Func<string, int, CancellationToken, Task<ServerStatus?>>? ping = null,
        Action<string>? log = null)
    {
        _ping = ping;
        _log = log;
    }

    private Task<ServerStatus?> Request(string host, int port, CancellationToken token, int attempt)
    {
        if (_ping is not null) return _ping(host, port, token);
        return ServerPinger.PingAsync(host, port, attempt == 2 ? RetryTimeout : null, token,
            failure => _log?.Invoke($"[server-status] attempt={attempt} {failure}"));
    }

    private Pending Start(string host, int port)
    {
        var stop = new CancellationTokenSource();
        // Preserve the original task: a ready response must be consumed synchronously.
        return new Pending(host, port, Stopwatch.GetTimestamp(), stop, Request(host, port, stop.Token, 1));
    }

    public void WarmUp(string host, int port) => _pending ??= Start(host, port);

    public async Task<ServerStatus?> PingAsync(string host, int port, CancellationToken token)
    {
        var pending = _pending;
        _pending = null;
        if (pending is not null && (pending.Port != port ||
            !string.Equals(host, pending.Host, StringComparison.OrdinalIgnoreCase)))
        {
            pending.Stop.Cancel();
            pending.Stop.Dispose();
            pending = null;
        }

        if (pending is null && token.IsCancellationRequested) return null;
        pending ??= Start(host, port);
        using var stop = pending.Stop;
        using var registration = token.Register(stop.Cancel);
        try
        {
            var first = pending.Result;
            var remaining = SlowResponse - Stopwatch.GetElapsedTime(pending.Started);
            if (!first.IsCompleted && remaining > TimeSpan.Zero)
            {
                await Task.WhenAny(first, Task.Delay(remaining, stop.Token)).ConfigureAwait(false);
            }

            if (stop.IsCancellationRequested) return null;
            if (first.IsCompleted)
            {
                var status = await first.ConfigureAwait(false);
                if (status is not null) return status;

                await Task.Delay(RetryDelay, stop.Token).ConfigureAwait(false);
                return await Request(host, port, stop.Token, 2).ConfigureAwait(false);
            }

            // A connection may accept the request, then close silently several seconds later.
            // Keep a slow but healthy reply eligible while racing the one allowed retry.
            _log?.Invoke($"[server-status] pending={Stopwatch.GetElapsedTime(pending.Started).TotalMilliseconds:F0}ms retry=parallel");
            var second = Request(host, port, stop.Token, 2);
            var completed = await Task.WhenAny(first, second).ConfigureAwait(false);
            var statusTask = completed;
            var result = await completed.ConfigureAwait(false);
            if (result is null)
            {
                statusTask = completed == first ? second : first;
                result = await statusTask.ConfigureAwait(false);
            }
            if (result is not null)
            {
                _log?.Invoke($"[server-status] answered={(statusTask == first ? 1 : 2)} elapsed={Stopwatch.GetElapsedTime(pending.Started).TotalMilliseconds:F0}ms");
            }
            return result;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            stop.Cancel();
        }
    }
}
