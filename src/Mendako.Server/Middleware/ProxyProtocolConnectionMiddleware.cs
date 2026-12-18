using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Mendako.Middleware
{
    public static class ProxyProtocolConnectionMiddleware
    {
        private static readonly byte[] V2Signature =
        [
            0x0D, 0x0A, 0x0D, 0x0A,
            0x00, 0x0D, 0x0A, 0x51,
            0x55, 0x49, 0x54, 0x0A,
        ];

        public static ListenOptions UseLoopbackProxyProtocol(this ListenOptions options)
        {
            options.Use(next => context => ProcessAsync(context, next));
            return options;
        }

        private static async Task ProcessAsync(ConnectionContext context, ConnectionDelegate next)
        {
            var input = context.Transport.Input;

            try
            {
                while (true)
                {
                    var result = await input.ReadAsync(context.ConnectionClosed).ConfigureAwait(false);
                    var buffer = result.Buffer;

                    if (buffer.Length == 0)
                    {
                        input.AdvanceTo(buffer.Start, buffer.End);
                        if (result.IsCompleted)
                        {
                            break;
                        }
                        continue;
                    }

                    if (!MatchesV2Prefix(buffer))
                    {
                        input.AdvanceTo(buffer.Start, buffer.Start);
                        break;
                    }

                    if (buffer.Length < 16)
                    {
                        input.AdvanceTo(buffer.Start, buffer.End);
                        if (result.IsCompleted)
                        {
                            break;
                        }
                        continue;
                    }

                    Span<byte> header = stackalloc byte[16];
                    buffer.Slice(0, 16).CopyTo(header);

                    var verCmd = header[12];
                    if ((verCmd >> 4) != 0x02)
                    {
                        input.AdvanceTo(buffer.Start, buffer.Start);
                        break;
                    }

                    var addrLen = BinaryPrimitives.ReadUInt16BigEndian(header[14..16]);
                    var totalHeaderLen = 16 + addrLen;
                    if (buffer.Length < totalHeaderLen)
                    {
                        input.AdvanceTo(buffer.Start, buffer.End);
                        if (result.IsCompleted)
                        {
                            break;
                        }
                        continue;
                    }

                    if (addrLen <= 256)
                    {
                        var addrBytes = new byte[addrLen];
                        buffer.Slice(16, addrLen).CopyTo(addrBytes);
                        ApplyV2Endpoint(context, verCmd & 0x0F, header[13], addrBytes);
                    }

                    var consumed = buffer.GetPosition(totalHeaderLen);
                    input.AdvanceTo(consumed, consumed);
                    break;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }

            await next(context).ConfigureAwait(false);
        }

        private static bool MatchesV2Prefix(in ReadOnlySequence<byte> buffer)
        {
            var checkLen = (int)Math.Min(buffer.Length, V2Signature.Length);
            Span<byte> head = stackalloc byte[checkLen];
            buffer.Slice(0, checkLen).CopyTo(head);

            for (var i = 0; i < checkLen; i++)
            {
                if (head[i] != V2Signature[i])
                {
                    return false;
                }
            }

            return true;
        }

        private static void ApplyV2Endpoint(ConnectionContext context, int cmd, byte familyProto, ReadOnlySpan<byte> addrBytes)
        {
            if (cmd != 0x01)
            {
                return; // LOCAL command keeps existing RemoteEndPoint
            }

            var family = familyProto >> 4;
            if (family == 0x01 && addrBytes.Length >= 12)
            {
                var srcIp = new IPAddress(addrBytes[..4]);
                var dstIp = new IPAddress(addrBytes[4..8]);
                var srcPort = BinaryPrimitives.ReadUInt16BigEndian(addrBytes[8..10]);
                var dstPort = BinaryPrimitives.ReadUInt16BigEndian(addrBytes[10..12]);
                context.RemoteEndPoint = new IPEndPoint(srcIp, srcPort);
                context.LocalEndPoint = new IPEndPoint(dstIp, dstPort);
            }
            else if (family == 0x02 && addrBytes.Length >= 36)
            {
                var srcIp = new IPAddress(addrBytes[..16]);
                if (srcIp.IsIPv4MappedToIPv6)
                {
                    srcIp = srcIp.MapToIPv4();
                }
                var dstIp = new IPAddress(addrBytes[16..32]);
                if (dstIp.IsIPv4MappedToIPv6)
                {
                    dstIp = dstIp.MapToIPv4();
                }
                var srcPort = BinaryPrimitives.ReadUInt16BigEndian(addrBytes[32..34]);
                var dstPort = BinaryPrimitives.ReadUInt16BigEndian(addrBytes[34..36]);
                context.RemoteEndPoint = new IPEndPoint(srcIp, srcPort);
                context.LocalEndPoint = new IPEndPoint(dstIp, dstPort);
            }
        }
    }
}
