using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace HermesOvms.RuntimeManager;

public sealed record EndpointGeneration(Guid Generation, ServiceKind Service, Uri BaseUrl, string ModelAlias);

internal static class EndpointIdentity
{
    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable([Out] byte[]? buffer, ref int size, bool ordered, int family, int tableClass, uint reserved);

    internal static bool Matches(Process process, Socket connected, int port)
    {
        if (connected.LocalEndPoint is not IPEndPoint local || !local.Address.Equals(IPAddress.Loopback) ||
            connected.RemoteEndPoint is not IPEndPoint remote || !remote.Address.Equals(IPAddress.Loopback) ||
            remote.Port != port || process.HasExited) return false;
        return Matches(process, local.Port, port, null);
    }

    internal static bool Matches(Process process, int localPort, int port, Process? client)
    {
        if (process.HasExited || client?.HasExited == true) return false;
        int size = 0;
        const uint more = 122;
        if (GetExtendedTcpTable(null, ref size, false, 2, 5, 0) != more) return false;
        for (int attempt = 0; attempt < 3 && size is >= 4 and <= 4194304; attempt++)
        {
            var bytes = new byte[size];
            uint result = GetExtendedTcpTable(bytes, ref size, false, 2, 5, 0);
            if (result == more) continue;
            if (result != 0) return false;
            int count = BitConverter.ToInt32(bytes);
            if (count < 0 || count > (bytes.Length - 4) / 24) return false;
            bool serverFound = false, clientFound = client == null;
            for (int index = 0; index < count; index++)
            {
                var row = bytes.AsSpan(4 + index * 24, 24);
                if (BinaryPrimitives.ReadInt32LittleEndian(row) == 5 &&
                    row[4..8].SequenceEqual(IPAddress.Loopback.GetAddressBytes()) && row[12..16].SequenceEqual(row[4..8]))
                {
                    var source = BinaryPrimitives.ReadUInt16BigEndian(row[8..]);
                    var destination = BinaryPrimitives.ReadUInt16BigEndian(row[16..]);
                    var owner = BinaryPrimitives.ReadInt32LittleEndian(row[20..]);
                    serverFound |= source == port && destination == localPort && owner == process.Id;
                    clientFound |= source == localPort && destination == port && owner == client?.Id;
                }
            }
            return serverFound && clientFound && !process.HasExited && client?.HasExited != true;
        }
        return false;
    }

    internal static async Task<bool> ReadyAsync(ServiceDefinition config, Process child, CancellationToken token)
    {
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false,
            MaxResponseHeadersLength = 8, ConnectCallback = async (_, cancellation) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(IPAddress.Loopback, config.RestPort, cancellation);
                    if (!Matches(child, socket, config.RestPort)) throw new IOException("Unapproved peer.");
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            } };
        using var client = new HttpClient(handler) { MaxResponseContentBufferSize = 32768, Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            var bytes = await client.GetByteArrayAsync($"http://127.0.0.1:{config.RestPort}/v1/models", token);
            using var json = JsonDocument.Parse(bytes);
            return json.RootElement.GetProperty("data").EnumerateArray().Any(item => item.GetProperty("id").GetString() == config.ModelAlias);
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or InvalidOperationException or KeyNotFoundException) { return false; }
    }
}