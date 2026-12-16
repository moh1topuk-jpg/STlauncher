using STlauncher.Core.Server;

namespace STlauncher.Core.Tests;

public class ServerStatusProbeTests
{
    private static readonly ServerStatus Status = new("test", 42, 100, null, 0, null);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstRefreshReusesEarlyPingOnlyOnce(bool readyBeforeWindow)
    {
        var reply = new TaskCompletionSource<ServerStatus?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var probe = new ServerStatusProbe((_, _, _) =>
            ++calls == 1 ? reply.Task : Task.FromResult<ServerStatus?>(Status with { Online = 43 }));

        probe.WarmUp("SERVER", 25565);
        Assert.Equal(1, calls);
        if (readyBeforeWindow) reply.SetResult(Status);
        var first = probe.PingAsync("server", 25565, default);
        Assert.Equal(readyBeforeWindow, first.IsCompleted);
        if (!readyBeforeWindow) reply.SetResult(Status);
        Assert.Same(Status, await first);
        Assert.Equal(1, calls);

        Assert.Equal(43, (await probe.PingAsync("server", 25565, default))?.Online);
        Assert.Equal(2, calls);
    }

    [Theory]
    [InlineData("other", 25565)]
    [InlineData("server", 25566)]
    public async Task ChangedEndpointCancelsEarlyPingAndFetchesNewCount(string host, int port)
    {
        var first = new TaskCompletionSource<ServerStatus?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new ServerStatusProbe((h, p, token) =>
        {
            if (h == host && p == port) return Task.FromResult<ServerStatus?>(Status);
            token.Register(() => first.TrySetResult(null));
            return first.Task;
        });

        probe.WarmUp("server", 25565);
        Assert.Same(Status, await probe.PingAsync(host, port, default).WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.True(first.Task.IsCompleted);
    }

    [Fact]
    public async Task ChangingBuildWhileAwaitingFirstReplyCancelsThePing()
    {
        var reply = new TaskCompletionSource<ServerStatus?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new ServerStatusProbe((_, _, token) =>
        {
            token.Register(() => reply.TrySetResult(null));
            return reply.Task;
        });

        using var stop = new CancellationTokenSource();
        probe.WarmUp("server", 25565);
        var first = probe.PingAsync("server", 25565, stop.Token);
        stop.Cancel();
        Assert.Null(await first.WaitAsync(TimeSpan.FromSeconds(1)));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task MissingResponseGetsOneRetry(bool warmUp, bool recovered)
    {
        var calls = 0;
        var probe = new ServerStatusProbe((_, _, _) =>
            Task.FromResult(++calls == 2 && recovered ? Status : null));
        if (warmUp) probe.WarmUp("server", 25565);

        var result = await probe.PingAsync("server", 25565, default);
        Assert.Same(recovered ? Status : null, result);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task CancellationDuringDelaySkipsRetry()
    {
        var calls = 0;
        var probe = new ServerStatusProbe((_, _, _) =>
        {
            calls++;
            return Task.FromResult<ServerStatus?>(null);
        });
        using var stop = new CancellationTokenSource();
        var pending = probe.PingAsync("server", 25565, stop.Token);
        stop.Cancel();
        Assert.Null(await pending);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ValidZeroOrHiddenCountNeedsNoRetry(bool hasOnline)
    {
        var calls = 0;
        var response = Status with { Online = 0, HasOnline = hasOnline };
        var probe = new ServerStatusProbe((_, _, _) =>
        {
            calls++;
            return Task.FromResult<ServerStatus?>(response);
        });
        Assert.Same(response, await probe.PingAsync("server", 25565, default));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StalledWarmUpAllowsOneOverlappingRequestAndCancelsTheLoser(bool secondWins)
    {
        var calls = 0;
        var first = new TaskCompletionSource<ServerStatus?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<ServerStatus?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new ServerStatusProbe((_, _, token) =>
        {
            var attempt = Interlocked.Increment(ref calls);
            var reply = attempt == 1 ? first : second;
            token.Register(() => reply.TrySetCanceled());
            if (attempt == 2) started.SetResult();
            return reply.Task;
        });

        probe.WarmUp("server", 25565);
        var result = probe.PingAsync("server", 25565, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(first.Task.IsCompleted);
        (secondWins ? second : first).SetResult(Status);
        Assert.Same(Status, await result.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.True((secondWins ? first : second).Task.IsCanceled);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task FailedSecondAttemptDoesNotDiscardSlowFirstAnswer()
    {
        var first = new TaskCompletionSource<ServerStatus?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var retried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var probe = new ServerStatusProbe((_, _, _) =>
        {
            if (++calls == 1) return first.Task;
            retried.SetResult();
            return Task.FromResult<ServerStatus?>(null);
        });
        var result = probe.PingAsync("server", 25565, default);
        await retried.Task.WaitAsync(TimeSpan.FromSeconds(5));
        first.SetResult(Status);
        Assert.Same(Status, await result.WaitAsync(TimeSpan.FromSeconds(1)));
        Assert.Equal(2, calls);
    }
}
