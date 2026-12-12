using System;
using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TOpcUa.TransportBenchmarks;

/// <summary>通道边界使用相同线输入，业务恢复仍由两个客户端各自执行。</summary>
internal static class ChannelContract
{
    /// <summary>反向端口由父进程独占分配，同时传给两个宿主。</summary>
    internal static string ReverseEndpoint(int clientIndex)
    {
        var endpoints = Environment.GetEnvironmentVariable("OPCUA_TRANSPORT_REVERSE_ENDPOINTS")?.Split(';');
        if (endpoints != null)
        {
            if (endpoints.Length != FanoutContract.ClientCount || (uint)clientIndex >= (uint)endpoints.Length)
                throw new InvalidOperationException("The reverse listener endpoints do not match the client group.");
            return endpoints[clientIndex];
        }
        if (FanoutContract.ClientCount != 1) throw new InvalidOperationException("Each reverse client requires a dedicated listener endpoint.");
        return Environment.GetEnvironmentVariable("OPCUA_TRANSPORT_REVERSE_ENDPOINT")
            ?? throw new InvalidOperationException("The reverse listener endpoint is missing.");
    }

    /// <summary>只接受实际安装通道负载的名字，不能回退到普通读取。</summary>
    internal static bool IsWorkload(string workload) => workload is "FoundationTcp" or "FoundationTcpRecovery"
        or "ReverseConnect" or "ReverseConnectRecovery" or "TokenOverlap" or "ChannelFaultRecovery";

    /// <summary>独立坏连接覆盖截断 HEL、非法消息种类和过小缓冲；服务器必须拒绝且不能回送正常 ACK。</summary>
    internal static async ValueTask RejectMalformedAsync(string endpoint, int iteration, CancellationToken cancellationToken)
    {
        var uri = new Uri(endpoint);
        using var client = new TcpClient();
        await client.ConnectAsync(uri.Host, uri.Port, cancellationToken);
        using var stream = client.GetStream();
        var url = Encoding.UTF8.GetBytes(endpoint);
        var frame = new byte[32 + url.Length];
        "HELF"u8.CopyTo(frame);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4), frame.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(12), TransportContract.MaximumChunkBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(16), TransportContract.MaximumChunkBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(20), TransportContract.MaximumMessageBytes);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(28), url.Length);
        url.CopyTo(frame, 32);
        switch (iteration % 3)
        {
            case 0:
                await stream.WriteAsync(frame.AsMemory(0, 7), cancellationToken);
                client.Client.Shutdown(SocketShutdown.Send);
                break;
            case 1:
                "BADF"u8.CopyTo(frame);
                await stream.WriteAsync(frame, cancellationToken);
                break;
            default:
                BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(12), 1);
                await stream.WriteAsync(frame, cancellationToken);
                break;
        }
        var header = new byte[8];
        var count = 0;
        try
        {
            while (count < header.Length)
            {
                var read = await stream.ReadAsync(header.AsMemory(count), cancellationToken);
                if (read == 0) break;
                count += read;
            }
        }
        catch (IOException exception) when (exception.InnerException is SocketException) { return; }
        if (count != 0 && (count != 8 || !header.AsSpan(0, 4).SequenceEqual("ERRF"u8)))
            throw new InvalidOperationException("A malformed transport handshake was not rejected.");
        if (count == 8)
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            if (length < 16 || length > TransportContract.MaximumChunkBytes)
                throw new InvalidOperationException("The transport error frame length is invalid.");
            var body = new byte[length - 8];
            await stream.ReadExactlyAsync(body, cancellationToken);
            if ((BinaryPrimitives.ReadUInt32LittleEndian(body) & 0x80000000u) == 0)
                throw new InvalidOperationException("The transport error did not contain a bad status.");
        }
    }
}
