using System.Net;
using System.Net.Sockets;
using System.Text;
using STlauncher.Core.Server;

namespace STlauncher.Core.Tests;

public class ServerPingDiagnosticsTests
{
    private static async Task<(ServerStatus? Status, ServerPingFailure? Failure)> Exchange(
        Func<NetworkStream, Task> respond, CancellationToken token = default, int timeoutMs = 3000)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        ServerPingFailure? failure = null;
        var request = ServerPinger.PingAsync("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port,
            TimeSpan.FromMilliseconds(timeoutMs), token, error => failure = error);
        using (var peer = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(3)))
        {
            var stream = peer.GetStream();
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var length = await ServerPinger.ReadVarIntAsync(stream, guard.Token);
            Assert.InRange(length, 1, 100);
            var frames = new byte[length + 2];
            await stream.ReadExactlyAsync(frames, guard.Token);
            Assert.Equal(0, frames[0]);
            Assert.Equal(new byte[] { 1, 0 }, frames[^2..]);
            await respond(stream).WaitAsync(TimeSpan.FromSeconds(4));
        }
        return (await request.WaitAsync(TimeSpan.FromSeconds(4)), failure);
    }

    [Theory]
    [InlineData("", "status-header", "eof")]
    [InlineData("00", "status-header", "invalid-packet")]
    [InlineData("0800", "status-body", "eof")]
    [InlineData("0300027B", "status-body", "invalid-packet")]
    [InlineData("0300017B", "json", "invalid-json")]
    public async Task DistinguishesDisconnectsAndInvalidFrames(string hex, string stage, string reason)
    {
        var result = await Exchange(s => s.WriteAsync(Convert.FromHexString(hex)).AsTask());
        Assert.Null(result.Status);
        var error = Assert.IsType<ServerPingFailure>(result.Failure);
        Assert.Equal(stage, error.Stage);
        Assert.Equal(reason, error.Reason);
        Assert.InRange(error.ConnectedMs!.Value, 0, error.ElapsedMs);
        Assert.DoesNotContain("127.0.0.1", error.ToString());
    }

    [Fact]
    public async Task SilentConnectionIsATimeout()
    {
        var result = await Exchange(async s =>
            Assert.Equal(0, await s.ReadAsync(new byte[1])), timeoutMs: 700);
        Assert.Equal("status-header", result.Failure?.Stage);
        Assert.Equal("timeout", result.Failure?.Reason);
    }

    [Fact]
    public async Task CallerCancellationIsNotLoggedAsAnOutage()
    {
        using var stop = new CancellationTokenSource();
        var result = await Exchange(_ => { stop.Cancel(); return Task.CompletedTask; }, stop.Token);
        Assert.Null(result.Status);
        Assert.Null(result.Failure);
    }

    [Fact]
    public async Task MultibyteStatusSplitAcrossReadsSurvives()
    {
        var result = await Exchange(async stream =>
        {
            var json = Encoding.UTF8.GetBytes("""{"description":"Зима","players":{"online":42}}""");
            await stream.WriteAsync(new byte[] { (byte)(json.Length + 2), 0, (byte)json.Length });
            await stream.WriteAsync(json.AsMemory(0, 1));
            await stream.WriteAsync(json.AsMemory(1));
        });
        Assert.Null(result.Failure);
        Assert.Equal("Зима", result.Status?.Motd);
        Assert.Equal(42, result.Status?.Online);
    }
}
