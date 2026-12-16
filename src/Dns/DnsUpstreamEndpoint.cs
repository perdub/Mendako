using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;

namespace Mendako.Dns
{
    public sealed class DnsUpstreamEndpoint : IDisposable
    {
        private static readonly Lazy<DnsStubResolver> BootstrapResolver = new(() => new DnsStubResolver());

        private readonly FastUdpUpstreamPool? _fastUdp;
        private readonly int _timeoutMs;

        public string RawAddress { get; }

        public DnsClient Client { get; }

        private DnsUpstreamEndpoint(
            string rawAddress,
            DnsClient client,
            FastUdpUpstreamPool? fastUdp,
            int timeoutMs)
        {
            RawAddress = rawAddress;
            Client = client;
            _fastUdp = fastUdp;
            _timeoutMs = timeoutMs;
        }

        public static async Task<DnsUpstreamEndpoint> CreateAsync(
            string rawAddress,
            int timeoutMs,
            CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(rawAddress);

            var trimmed = rawAddress.Trim();
            if (!trimmed.Contains("://", StringComparison.Ordinal))
            {
                trimmed = $"udp://{trimmed}";
            }

            var uri = new Uri(trimmed, UriKind.Absolute);
            var scheme = uri.Scheme.ToLowerInvariant();
            var addresses = await ResolveAddressesAsync(uri, cancellationToken).ConfigureAwait(false);
            if (addresses.Length == 0)
            {
                throw new InvalidOperationException($"Failed to resolve upstream host '{uri.IdnHost}'.");
            }

            var port = uri.Port;
            if (port < 0)
            {
                port = scheme switch
                {
                    "tls" or "quic" => 853,
                    "https" => 443,
                    _ => 53,
                };
            }

            var clampedTimeoutMs = Math.Clamp(timeoutMs, 200, 30_000);

            IClientTransport[] transports = scheme switch
            {
                "udp" => [new UdpClientTransport(port), new TcpClientTransport(port)],
                "tcp" => [new TcpClientTransport(port)],
                "https" => [new HttpsClientTransport(uri)],
                "tls" =>
                [
                    new TlsClientTransport(
                        new SslClientAuthenticationOptions
                        {
                            TargetHost = uri.IdnHost,
                            AllowTlsResume = true,
                        },
                        port),
                ],
                "quic" =>
                [
                    new QuicClientTransport(
                        new SslClientAuthenticationOptions
                        {
                            TargetHost = uri.IdnHost,
                        }),
                ],
                _ => throw new NotSupportedException($"Unsupported upstream scheme '{scheme}' in '{rawAddress}'."),
            };

            var client = new DnsClient(addresses, transports, disposeTransport: true, clampedTimeoutMs);
            FastUdpUpstreamPool? fastUdp = scheme == "udp"
                ? new FastUdpUpstreamPool(new IPEndPoint(addresses[0], port), clampedTimeoutMs)
                : null;

            return new DnsUpstreamEndpoint(rawAddress, client, fastUdp, clampedTimeoutMs);
        }

        public async Task<DnsMessage?> SendAsync(DnsMessage request, CancellationToken cancellationToken = default)
        {
            if (_fastUdp is not null && request.Questions.Count == 1 && request.TSigOptions is null)
            {
                var fastResponse = await _fastUdp.TrySendAsync(request, cancellationToken).ConfigureAwait(false);
                if (fastResponse is not null)
                {
                    return fastResponse;
                }
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_timeoutMs);
            return await Client.SendMessageAsync(request, timeoutCts.Token).ConfigureAwait(false);
        }

        public void Dispose()
        {
            _fastUdp?.Dispose();
        }

        private static async Task<IPAddress[]> ResolveAddressesAsync(Uri uri, CancellationToken cancellationToken)
        {
            if (uri.HostNameType != UriHostNameType.Dns)
            {
                return [IPAddress.Parse(uri.IdnHost)];
            }

            var domain = DomainName.Parse(uri.IdnHost);
            var resolver = BootstrapResolver.Value;
            var aTask = resolver.ResolveAsync<ARecord>(domain, RecordType.A, token: cancellationToken);
            var aaaaTask = resolver.ResolveAsync<AaaaRecord>(domain, RecordType.Aaaa, token: cancellationToken);

            await Task.WhenAll(aTask, aaaaTask).ConfigureAwait(false);

            return aTask.Result.Select(r => r.Address)
                .Concat(aaaaTask.Result.Select(r => r.Address))
                .Distinct()
                .ToArray();
        }

        private sealed class FastUdpUpstreamPool : IDisposable
        {
            private const int ChannelCount = 8;
            private readonly FastUdpChannel[] _channels;
            private int _nextIndex;

            public FastUdpUpstreamPool(IPEndPoint remoteEndPoint, int timeoutMs)
            {
                _channels = new FastUdpChannel[ChannelCount];
                for (var i = 0; i < ChannelCount; i++)
                {
                    _channels[i] = new FastUdpChannel(remoteEndPoint, timeoutMs);
                }
            }

            public Task<DnsMessage?> TrySendAsync(DnsMessage request, CancellationToken cancellationToken)
            {
                var idx = (uint)Interlocked.Increment(ref _nextIndex) % ChannelCount;
                return _channels[idx].TrySendAsync(request, cancellationToken);
            }

            public void Dispose()
            {
                foreach (var ch in _channels)
                {
                    ch.Dispose();
                }
            }
        }

        private sealed class FastUdpChannel : IDisposable
        {
            private readonly record struct PendingQuery(TaskCompletionSource<byte[]> Tcs, long DeadlineTickMs);

            private readonly Socket _socket;
            private readonly int _timeoutMs;
            private readonly ConcurrentDictionary<ushort, PendingQuery> _inflight = new();
            private readonly CancellationTokenSource _disposeCts = new();
            private readonly Task _receiveLoopTask;
            private readonly Task _timeoutSweepTask;
            private int _nextTxId;

            public FastUdpChannel(IPEndPoint remoteEndPoint, int timeoutMs)
            {
                _timeoutMs = timeoutMs;
                _socket = new Socket(remoteEndPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                _socket.ReceiveBufferSize = 2 * 1024 * 1024;
                _socket.SendBufferSize = 2 * 1024 * 1024;
                _socket.Connect(remoteEndPoint);
                _receiveLoopTask = Task.Run(ReceiveLoopAsync);
                _timeoutSweepTask = Task.Run(TimeoutSweepLoopAsync);
            }

            public async Task<DnsMessage?> TrySendAsync(DnsMessage request, CancellationToken cancellationToken)
            {
                if (_disposeCts.IsCancellationRequested)
                {
                    return null;
                }

                var txid = AllocateTxId(out var tcs);
                var rented = ArrayPool<byte>.Shared.Rent(512);
                int length;
                try
                {
                    if (!TryEncodeQuery(request, txid, rented, out length))
                    {
                        _inflight.TryRemove(txid, out _);
                        return null;
                    }

                    var sent = _socket.Send(rented.AsSpan(0, length), SocketFlags.None, out var socketError);
                    if (socketError != SocketError.Success || sent != length)
                    {
                        if (socketError == SocketError.WouldBlock)
                        {
                            await _socket.SendAsync(rented.AsMemory(0, length), SocketFlags.None, cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            _inflight.TryRemove(txid, out _);
                            return null;
                        }
                    }
                }
                catch
                {
                    _inflight.TryRemove(txid, out _);
                    return null;
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }

                CancellationTokenRegistration ctReg = default;
                if (cancellationToken.CanBeCanceled)
                {
                    ctReg = cancellationToken.Register(static state =>
                    {
                        var (channel, id) = ((FastUdpChannel, ushort))state!;
                        if (channel._inflight.TryRemove(id, out var entry))
                        {
                            entry.Tcs.TrySetCanceled();
                        }
                    }, (this, txid));
                }

                try
                {
                    var responseBytes = await tcs.Task.ConfigureAwait(false);

                    // Fall back to TCP transport if upstream truncated the UDP response (TC=1).
                    if (responseBytes.Length >= 4 && (responseBytes[2] & 0x02) != 0)
                    {
                        return null;
                    }

                    var parsed = DnsMessage.Parse(new ArraySegment<byte>(responseBytes));
                    parsed.TransactionID = request.TransactionID;
                    return parsed;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    _inflight.TryRemove(txid, out _);
                    throw;
                }
                catch
                {
                    _inflight.TryRemove(txid, out _);
                    return null;
                }
                finally
                {
                    ctReg.Dispose();
                }
            }

            private ushort AllocateTxId(out TaskCompletionSource<byte[]> tcs)
            {
                tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                var deadline = Environment.TickCount64 + _timeoutMs;
                var pending = new PendingQuery(tcs, deadline);
                while (true)
                {
                    var candidate = unchecked((ushort)Interlocked.Increment(ref _nextTxId));
                    if (_inflight.TryAdd(candidate, pending))
                    {
                        return candidate;
                    }
                }
            }

            private async Task TimeoutSweepLoopAsync()
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
                try
                {
                    while (await timer.WaitForNextTickAsync(_disposeCts.Token).ConfigureAwait(false))
                    {
                        if (_inflight.IsEmpty)
                        {
                            continue;
                        }

                        var now = Environment.TickCount64;
                        foreach (var kvp in _inflight)
                        {
                            if (now >= kvp.Value.DeadlineTickMs && _inflight.TryRemove(kvp.Key, out var expired))
                            {
                                expired.Tcs.TrySetException(new TimeoutException("Upstream UDP query timed out."));
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
                {
                    // Expected on dispose
                }
            }

            private static bool TryEncodeQuery(DnsMessage request, ushort txid, byte[] buffer, out int totalLength)
            {
                totalLength = 0;
                if (request.Questions.Count != 1)
                {
                    return false;
                }

                var q = request.Questions[0];
                var includeOpt = request.IsDnsSecOk || request.IsEDnsEnabled;
                var span = buffer.AsSpan();
                BinaryPrimitives.WriteUInt16BigEndian(span, txid);

                ushort flags = 0;
                if (request.IsRecursionDesired)
                {
                    flags |= 0x0100;
                }
                if (request.IsAuthenticData)
                {
                    flags |= 0x0020;
                }
                if (request.IsCheckingDisabled)
                {
                    flags |= 0x0010;
                }

                BinaryPrimitives.WriteUInt16BigEndian(span[2..], flags);
                BinaryPrimitives.WriteUInt16BigEndian(span[4..], 1); // QDCOUNT = 1
                BinaryPrimitives.WriteUInt16BigEndian(span[6..], 0); // ANCOUNT
                BinaryPrimitives.WriteUInt16BigEndian(span[8..], 0); // NSCOUNT
                BinaryPrimitives.WriteUInt16BigEndian(span[10..], includeOpt ? (ushort)1 : (ushort)0);

                var pos = 12;
                var labels = q.Name.Labels;
                for (var i = 0; i < labels.Length; i++)
                {
                    var label = labels[i];
                    if (string.IsNullOrEmpty(label))
                    {
                        continue;
                    }

                    var maxBytes = Encoding.ASCII.GetMaxByteCount(label.Length);
                    if (pos + 1 + maxBytes + 16 > buffer.Length)
                    {
                        return false;
                    }

                    var written = Encoding.ASCII.GetBytes(label.AsSpan(), span[(pos + 1)..]);
                    if (written > 63)
                    {
                        return false;
                    }

                    buffer[pos] = (byte)written;
                    pos += 1 + written;
                }

                buffer[pos++] = 0; // Root terminator
                BinaryPrimitives.WriteUInt16BigEndian(span[pos..], (ushort)q.RecordType);
                pos += 2;
                BinaryPrimitives.WriteUInt16BigEndian(span[pos..], (ushort)q.RecordClass);
                pos += 2;

                if (includeOpt)
                {
                    if (pos + 11 > buffer.Length)
                    {
                        return false;
                    }

                    buffer[pos++] = 0x00; // Root name
                    BinaryPrimitives.WriteUInt16BigEndian(span[pos..], 41); // OPT
                    pos += 2;
                    BinaryPrimitives.WriteUInt16BigEndian(span[pos..], 4096); // UDP payload size
                    pos += 2;
                    buffer[pos++] = 0x00; // Extended RCODE
                    buffer[pos++] = 0x00; // EDNS version
                    BinaryPrimitives.WriteUInt16BigEndian(span[pos..], request.IsDnsSecOk ? (ushort)0x8000 : (ushort)0x0000);
                    pos += 2;
                    BinaryPrimitives.WriteUInt16BigEndian(span[pos..], 0); // RDLEN
                    pos += 2;
                }

                totalLength = pos;
                return true;
            }

            private async Task ReceiveLoopAsync()
            {
                var buffer = new byte[4096];
                try
                {
                    while (!_disposeCts.IsCancellationRequested)
                    {
                        var received = await _socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, _disposeCts.Token).ConfigureAwait(false);
                        if (received < 12)
                        {
                            continue;
                        }

                        var txid = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(0, 2));
                        if (_inflight.TryRemove(txid, out var pending))
                        {
                            var copy = GC.AllocateUninitializedArray<byte>(received);
                            Buffer.BlockCopy(buffer, 0, copy, 0, received);
                            pending.Tcs.TrySetResult(copy);
                        }
                    }
                }
                catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
                {
                    // Expected on disposal
                }
                catch
                {
                    // Socket closed or fatal error
                }
                finally
                {
                    foreach (var kvp in _inflight)
                    {
                        if (_inflight.TryRemove(kvp.Key, out var pending))
                        {
                            pending.Tcs.TrySetCanceled();
                        }
                    }
                }
            }

            public void Dispose()
            {
                _disposeCts.Cancel();
                try
                {
                    _socket.Dispose();
                }
                catch
                {
                    // Ignore dispose errors
                }
                _disposeCts.Dispose();
            }
        }
    }
}
