using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace STlauncher.Core.Server;

public sealed record ServerStatus(
    string Motd,
    int Online,
    int Max,
    string? VersionName,
    int ProtocolVersion,
    byte[]? Favicon,
    bool HasOnline = true);

/// <summary>Safe to log without disclosing the endpoint, player names or server response.</summary>
public sealed record ServerPingFailure(string Stage, string Reason, long ElapsedMs, long? ConnectedMs)
{
    public override string ToString() =>
        $"stage={Stage} reason={Reason} elapsed={ElapsedMs}ms" +
        (ConnectedMs is { } ms ? $" connected={ms}ms" : string.Empty);
}

/// <summary>
/// Minecraft Server List Ping. Connects over TCP and reads the status the server already
/// answers to the game client, which is where the icon (favicon) and MOTD come from.
/// </summary>
public static class ServerPinger
{
    public const int DefaultPort = 25565;

    public static async Task<ServerStatus?> PingAsync(
        string host,
        int port = DefaultPort,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default,
        Action<ServerPingFailure>? onFailure = null)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return null;
        }

        var limit = timeout ?? TimeSpan.FromSeconds(5);

        // ReadTimeout/WriteTimeout have no effect on asynchronous socket operations, so the
        // old code only ever guarded the connect: a server that completed the handshake and
        // then went silent hung the caller forever. One linked token covers every step.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(limit);
        var token = linked.Token;
        var watch = Stopwatch.StartNew();
        var stage = "connect";
        long? connectedMs = null;
        try
        {
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(host, port, token).ConfigureAwait(false);
            connectedMs = watch.ElapsedMilliseconds;
            stage = "send";
            using var stream = client.GetStream();
            await WriteRequestAsync(stream, host, port, token).ConfigureAwait(false);

            stage = "status-header";
            var length = await ReadPacketLengthAsync(stream, token).ConfigureAwait(false);
            stage = "status-body";
            var json = await ReadStatusJsonAsync(stream, length, token).ConfigureAwait(false);
            stage = "json";
            return Parse(json);
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested && onFailure is not null)
            {
                var reason = token.IsCancellationRequested ? "timeout" : ex.GetBaseException() switch
                {
                    EndOfStreamException => "eof",
                    SocketException socket => socket.SocketErrorCode.ToString(),
                    InvalidDataException => "invalid-packet",
                    JsonException => "invalid-json",
                    var other => other.GetType().Name
                };
                onFailure(new ServerPingFailure(stage, reason, watch.ElapsedMilliseconds, connectedMs));
            }
            return null;
        }
    }

    /// <summary>
    /// The status and how far away the server is: after the status the client sends the
    /// protocol's ping packet and times the pong, exactly as the game's server list does
    /// for its bars. A server that answers the status but not the ping is timed by the
    /// status itself. Null milliseconds: no answer at all.
    /// </summary>
    public static async Task<(ServerStatus? Status, int? Milliseconds)> MeasureAsync(
        string host,
        int port = DefaultPort,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return (null, null);
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        linked.CancelAfter(timeout ?? TimeSpan.FromSeconds(5));
        var token = linked.Token;

        try
        {
            using var client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(host, port, token).ConfigureAwait(false);
            using var stream = client.GetStream();

            var watch = Stopwatch.StartNew();
            await WriteRequestAsync(stream, host, port, token).ConfigureAwait(false);
            var length = await ReadPacketLengthAsync(stream, token).ConfigureAwait(false);
            var json = await ReadStatusJsonAsync(stream, length, token).ConfigureAwait(false);
            var statusMs = (int)watch.ElapsedMilliseconds;

            var status = Parse(json);

            try
            {
                // Ping: length 9, id 0x01, eight bytes the server sends back unchanged.
                var ping = new byte[10];
                ping[0] = 0x09;
                ping[1] = 0x01;
                BinaryPrimitives.WriteInt64BigEndian(ping.AsSpan(2), Environment.TickCount64);

                watch.Restart();
                await stream.WriteAsync(ping, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);

                var pong = new byte[10];
                var read = 0;

                while (read < pong.Length)
                {
                    var chunk = await stream.ReadAsync(pong.AsMemory(read), token).ConfigureAwait(false);

                    if (chunk == 0)
                    {
                        return (status, statusMs);
                    }

                    read += chunk;
                }

                return pong[0] == 0x09 && pong[1] == 0x01 && pong.AsSpan(2).SequenceEqual(ping.AsSpan(2))
                    ? (status, (int)watch.ElapsedMilliseconds)
                    : (status, statusMs);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return (status, statusMs);
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, null);
        }
    }

    private static async Task WriteRequestAsync(
        Stream stream,
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        using var payload = new MemoryStream();

        WriteVarInt(payload, 0x00);
        WriteVarInt(payload, -1); // "unknown" protocol: the server replies with its own version
        WriteString(payload, host);

        var portBytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(portBytes, (ushort)port);
        payload.Write(portBytes);

        WriteVarInt(payload, 1); // next state: status

        var body = payload.ToArray();

        using var packet = new MemoryStream();
        WriteVarInt(packet, body.Length);
        packet.Write(body);
        // Status request: length 1, packet id 0. Send both frames in one write.
        packet.WriteByte(1);
        packet.WriteByte(0);
        await stream.WriteAsync(packet.ToArray(), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> ReadPacketLengthAsync(Stream stream, CancellationToken token)
    {
        var length = await ReadPacketIntAsync(stream, token).ConfigureAwait(false);
        if (length <= 0 || length > 8 * 1024 * 1024) throw new InvalidDataException();
        return length;
    }

    private static async Task<string> ReadStatusJsonAsync(Stream stream, int length, CancellationToken token)
    {
        var buffer = new byte[length];
        await stream.ReadExactlyAsync(buffer, token).ConfigureAwait(false);

        using var memory = new MemoryStream(buffer);
        var id = await ReadPacketIntAsync(memory, token).ConfigureAwait(false);
        var size = await ReadPacketIntAsync(memory, token).ConfigureAwait(false);
        if (id != 0 || size < 0 || size != memory.Length - memory.Position) throw new InvalidDataException();
        return Encoding.UTF8.GetString(buffer, (int)memory.Position, size);
    }

    public static ServerStatus Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var motd = root.TryGetProperty("description", out var description)
            ? Flatten(description).Trim()
            : string.Empty;

        var online = 0;
        var hasOnline = false;
        var max = 0;

        if (root.TryGetProperty("players", out var players))
        {
            if (players.TryGetProperty("online", out var onlineValue) && onlineValue.ValueKind == JsonValueKind.Number && onlineValue.TryGetInt32(out var o) && o >= 0)
            {
                online = o;
                hasOnline = true;
            }

            if (players.TryGetProperty("max", out var maxValue) && maxValue.TryGetInt32(out var m))
            {
                max = m;
            }
        }

        string? versionName = null;
        var protocol = 0;

        if (root.TryGetProperty("version", out var version))
        {
            if (version.TryGetProperty("name", out var name))
            {
                versionName = name.GetString();
            }

            if (version.TryGetProperty("protocol", out var protocolValue) && protocolValue.TryGetInt32(out var p))
            {
                protocol = p;
            }
        }

        byte[]? favicon = null;

        if (root.TryGetProperty("favicon", out var faviconValue) &&
            faviconValue.ValueKind == JsonValueKind.String)
        {
            favicon = DecodeFavicon(faviconValue.GetString());
        }

        return new ServerStatus(motd, online, max, versionName, protocol, favicon, hasOnline);
    }

    public static byte[]? DecodeFavicon(string? value)
    {
        const string prefix = "data:image/png;base64,";

        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            return Convert.FromBase64String(value[prefix.Length..]);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>MOTD can be a plain string or a chat component tree.</summary>
    public static string Flatten(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return StripFormatting(element.GetString() ?? string.Empty);

            case JsonValueKind.Array:
                var list = new StringBuilder();
                foreach (var child in element.EnumerateArray())
                {
                    list.Append(Flatten(child));
                }

                return list.ToString();

            case JsonValueKind.Object:
                var text = new StringBuilder();

                if (element.TryGetProperty("text", out var inner))
                {
                    text.Append(Flatten(inner));
                }

                if (element.TryGetProperty("extra", out var extra))
                {
                    text.Append(Flatten(extra));
                }

                return text.ToString();

            default:
                return string.Empty;
        }
    }

    /// <summary>Removes legacy colour codes such as "§a".</summary>
    public static string StripFormatting(string value)
    {
        var result = new StringBuilder(value.Length);

        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\u00a7' && i + 1 < value.Length)
            {
                i++;
                continue;
            }

            result.Append(value[i]);
        }

        return result.ToString();
    }

    public static void WriteVarInt(Stream stream, int value)
    {
        var unsigned = (uint)value;

        do
        {
            var current = (byte)(unsigned & 0x7F);
            unsigned >>= 7;

            if (unsigned != 0)
            {
                current |= 0x80;
            }

            stream.WriteByte(current);
        }
        while (unsigned != 0);
    }

    public static async Task<int> ReadVarIntAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        try { return await ReadPacketIntAsync(stream, cancellationToken).ConfigureAwait(false); }
        catch (EndOfStreamException) { return -1; }
        catch (InvalidDataException) { return -1; }
    }

    private static async Task<int> ReadPacketIntAsync(Stream stream, CancellationToken cancellationToken)
    {
        var result = 0;
        var shift = 0;
        var buffer = new byte[1];

        while (true)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);

            if (read == 0) throw new EndOfStreamException();

            result |= (buffer[0] & 0x7F) << shift;

            if ((buffer[0] & 0x80) == 0)
            {
                return result;
            }

            shift += 7;

            if (shift >= 35) throw new InvalidDataException();
        }
    }

    private static void WriteString(Stream stream, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteVarInt(stream, bytes.Length);
        stream.Write(bytes);
    }
}