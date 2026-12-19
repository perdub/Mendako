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
        private static readonly HttpClient SharedDohHttpClient = new(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        });

        private static readonly TimeSpan RefreshTtl = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan ErrorRefreshCooldown = TimeSpan.FromSeconds(30);

        private readonly string _scheme;
        private readonly Uri _uri;
        private readonly bool _isHostname;
        private readonly int _port;
        private readonly int _timeoutMs;
        private readonly SemaphoreSlim _refreshLock = new(1, 1);

        private UpstreamTarget _target;
        private int _disposed;

        public string RawAddress { get; }

        public DnsClient Client => Volatile.Read(ref _target).Client;

        private sealed class UpstreamTarget(
            IPAddress[] addresses,
            DnsClient client,
            FastUdpUpstreamPool? fastUdp,
            long resolvedAtTicks)
        {
            public IPAddress[] Addresses { get; } = addresses;

            public DnsClient Client { get; } = client;

            public FastUdpUpstreamPool? FastUdp { get; } = fastUdp;

            public long ResolvedAtTicks { get; } = resolvedAtTicks;
        }

        private DnsUpstreamEndpoint(
            string rawAddress,
            string scheme,
            Uri uri,
            bool isHostname,
            int port,
            UpstreamTarget target,
            int timeoutMs)
        {
            RawAddress = rawAddress;
            _scheme = scheme;
            _uri = uri;
            _isHostname = isHostname;
            _port = port;
            _target = target;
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
            var target = BuildTarget(rawAddress, scheme, uri, addresses, port, clampedTimeoutMs);
            var isHostname = uri.HostNameType == UriHostNameType.Dns;

            return new DnsUpstreamEndpoint(rawAddress, scheme, uri, isHostname, port, target, clampedTimeoutMs);
        }

        private static UpstreamTarget BuildTarget(
            string rawAddress,
            string scheme,
            Uri uri,
            IPAddress[] addresses,
            int port,
            int clampedTimeoutMs)
        {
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

            return new UpstreamTarget(addresses, client, fastUdp, Environment.TickCount64);
        }

        private bool ShouldRefresh(UpstreamTarget target, TimeSpan interval)
        {
            if (!_isHostname || Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            var elapsedMs = unchecked(Environment.TickCount64 - target.ResolvedAtTicks);
            return elapsedMs >= (long)interval.TotalMilliseconds;
        }

        private void TriggerBackgroundRefresh(TimeSpan minAge)
        {
            var current = Volatile.Read(ref _target);
            if (!ShouldRefresh(current, minAge))
            {
                return;
            }

            _ = Task.Run(() => RefreshAddressesAsync(minAge, CancellationToken.None));
        }

        private async Task<bool> RefreshAddressesAsync(TimeSpan minAge, CancellationToken cancellationToken)
        {
            if (!_isHostname || Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            if (!await _refreshLock.WaitAsync(0, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            try
            {
                var current = Volatile.Read(ref _target);
                if (!ShouldRefresh(current, minAge))
                {
                    return false;
                }

                IPAddress[] resolved;
                try
                {
                    resolved = await ResolveAddressesAsync(_uri, cancellationToken).ConfigureAwait(false);
                }
                catch
                {
                    // Keep the existing working target when bootstrap re-resolution fails.
                    return false;
                }

                if (resolved.Length == 0)
                {
                    return false;
                }

                if (AddressesEqual(current.Addresses, resolved))
                {
                    var refreshed = new UpstreamTarget(current.Addresses, current.Client, current.FastUdp, Environment.TickCount64);
                    Interlocked.Exchange(ref _target, refreshed);
                    return false;
                }

                var next = BuildTarget(RawAddress, _scheme, _uri, resolved, _port, _timeoutMs);
                var previous = Interlocked.Exchange(ref _target, next);
                DisposeTargetDelayed(previous);
                return true;
            }
            finally
            {
                _refreshLock.Release();
            }
        }

        private static bool AddressesEqual(IPAddress[] a, IPAddress[] b)
        {
            if (a.Length != b.Length)
            {
                return false;
            }

            for (var i = 0; i < a.Length; i++)
            {
                if (!a[i].Equals(b[i]))
                {
                    return false;
                }
            }

            return true;
        }

        private static void DisposeTargetDelayed(UpstreamTarget target)
        {
            if (target.FastUdp is null)
            {
                return;
            }

            var fastUdp = target.FastUdp;
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
                fastUdp.Dispose();
            });
        }

        public async Task<DnsMessage?> SendAsync(DnsMessage request, CancellationToken cancellationToken = default)
        {
            var target = Volatile.Read(ref _target);
            TriggerBackgroundRefresh(RefreshTtl);

            try
            {
                var response = await SendCoreAsync(target, request, cancellationToken).ConfigureAwait(false);
                if (response is not null)
                {
                    return response;
                }

                if (ShouldRefresh(target, ErrorRefreshCooldown)
                    && await RefreshAddressesAsync(ErrorRefreshCooldown, cancellationToken).ConfigureAwait(false))
                {
                    return await SendCoreAsync(Volatile.Read(ref _target), request, cancellationToken).ConfigureAwait(false);
                }

                return null;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                if (ShouldRefresh(target, ErrorRefreshCooldown)
                    && await RefreshAddressesAsync(ErrorRefreshCooldown, cancellationToken).ConfigureAwait(false))
                {
                    return await SendCoreAsync(Volatile.Read(ref _target), request, cancellationToken).ConfigureAwait(false);
                }

                throw;
            }
        }

        private async Task<DnsMessage?> SendCoreAsync(UpstreamTarget target, DnsMessage request, CancellationToken cancellationToken)
        {
            if (target.FastUdp is not null && request.Questions.Count == 1 && request.TSigOptions is null)
            {
                var fastResponse = await target.FastUdp.TrySendAsync(request, cancellationToken).ConfigureAwait(false);
                if (fastResponse is not null)
                {
                    return fastResponse;
                }
            }

            if (ShouldUseLosslessTxtWireFallback(request))
            {
                var rawTxtResponse = await TrySendTxtWireFallbackAsync(target, request, cancellationToken).ConfigureAwait(false);
                if (rawTxtResponse is not null)
                {
                    return rawTxtResponse;
                }
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_timeoutMs);
            return await target.Client.SendMessageAsync(request, timeoutCts.Token).ConfigureAwait(false);
        }

        private bool ShouldUseLosslessTxtWireFallback(DnsMessage request)
        {
            if (request.Questions.Count != 1 || request.TSigOptions is not null)
            {
                return false;
            }

            var qType = request.Questions[0].RecordType;
            return (qType == RecordType.Txt || qType == RecordType.Any)
                && _scheme is "udp" or "tcp" or "tls" or "https";
        }

        private async Task<DnsMessage?> TrySendTxtWireFallbackAsync(UpstreamTarget target, DnsMessage request, CancellationToken cancellationToken)
        {
            var rented = ArrayPool<byte>.Shared.Rent(512);
            byte[] queryBytes;
            try
            {
                var txid = _scheme == "https" ? (ushort)0 : unchecked((ushort)Random.Shared.Next(1, 65536));
                if (!FastUdpChannel.TryEncodeQuery(request, txid, rented, out var queryLen))
                {
                    return null;
                }

                queryBytes = rented.AsSpan(0, queryLen).ToArray();
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_timeoutMs);

            try
            {
                byte[]? wireResponse = _scheme switch
                {
                    "https" => await QueryDohWireAsync(_uri, queryBytes, timeoutCts.Token).ConfigureAwait(false),
                    "tcp" or "udp" => await QueryTcpWireAsync(target.Addresses[0], _port, queryBytes, useTls: false, null, timeoutCts.Token).ConfigureAwait(false),
                    "tls" => await QueryTcpWireAsync(target.Addresses[0], _port, queryBytes, useTls: true, _uri.IdnHost, timeoutCts.Token).ConfigureAwait(false),
                    _ => null,
                };

                if (wireResponse is null || wireResponse.Length < 12)
                {
                    return null;
                }

                var parsed = DnsMessage.Parse(wireResponse);
                parsed.TransactionID = request.TransactionID;
                DnsRecordHelper.PatchUtf8TxtRecordsFromWire(wireResponse, parsed);
                return parsed;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        private static async Task<byte[]?> QueryDohWireAsync(Uri uri, byte[] queryBytes, CancellationToken cancellationToken)
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, uri);
            req.Content = new ByteArrayContent(queryBytes);
            req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/dns-message");
            req.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("application/dns-message"));

            using var resp = await SharedDohHttpClient.SendAsync(req, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return null;
            }

            return await resp.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }

        private static async Task<byte[]?> QueryTcpWireAsync(
            IPAddress address,
            int port,
            byte[] queryBytes,
            bool useTls,
            string? targetHost,
            CancellationToken cancellationToken)
        {
            using var client = new TcpClient(address.AddressFamily);
            await client.ConnectAsync(address, port, cancellationToken).ConfigureAwait(false);
            Stream stream = client.GetStream();
            SslStream? sslStream = null;
            if (useTls)
            {
                sslStream = new SslStream(stream, leaveInnerStreamOpen: false);
                await sslStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = targetHost,
                }, cancellationToken).ConfigureAwait(false);
                stream = sslStream;
            }

            await using (sslStream is not null ? sslStream : stream)
            {
                var framed = new byte[2 + queryBytes.Length];
                BinaryPrimitives.WriteUInt16BigEndian(framed.AsSpan(0, 2), (ushort)queryBytes.Length);
                Buffer.BlockCopy(queryBytes, 0, framed, 2, queryBytes.Length);
                await stream.WriteAsync(framed, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

                var lenBuf = new byte[2];
                await ReadExactlyAsync(stream, lenBuf, cancellationToken).ConfigureAwait(false);
                var msgLen = BinaryPrimitives.ReadUInt16BigEndian(lenBuf);
                if (msgLen < 12)
                {
                    return null;
                }

                var msgBuf = new byte[msgLen];
                await ReadExactlyAsync(stream, msgBuf, cancellationToken).ConfigureAwait(false);
                return msgBuf;
            }
        }

        private static async Task ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
        {
            var offset = 0;
            while (offset < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new EndOfStreamException("Unexpected EOF reading DNS TCP response.");
                }
                offset += read;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            Volatile.Read(ref _target).FastUdp?.Dispose();
            _refreshLock.Dispose();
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
            private static readonly int ChannelCount = Math.Clamp(Environment.ProcessorCount * 2, 8, 16);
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
                var idx = (uint)Interlocked.Increment(ref _nextIndex) % (uint)_channels.Length;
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
            private readonly record struct RentedResponse(byte[] Buffer, int Length);

            private sealed class PendingSlot(FastUdpChannel owner, ushort txid, long deadlineTickMs)
            {
                public FastUdpChannel Owner { get; } = owner;
                public ushort TxId { get; } = txid;
                public long DeadlineTickMs { get; } = deadlineTickMs;
                public TaskCompletionSource<RentedResponse> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

                public bool TryComplete(byte[] buffer, int length)
                    => Tcs.TrySetResult(new RentedResponse(buffer, length));

                public void DrainBufferIfCompleted()
                {
                    if (Tcs.Task.IsCompletedSuccessfully)
                    {
                        var r = Tcs.Task.Result;
                        if (r.Buffer.Length > 0)
                        {
                            ArrayPool<byte>.Shared.Return(r.Buffer);
                        }
                    }
                }
            }

            private readonly Socket _socket;
            private readonly int _timeoutMs;
            private readonly PendingSlot?[] _slots = new PendingSlot?[65536];
            private readonly CancellationTokenSource _disposeCts = new();
            private int _pendingCount;
            private int _nextTxId;

            public FastUdpChannel(IPEndPoint remoteEndPoint, int timeoutMs)
            {
                _timeoutMs = timeoutMs;
                _socket = new Socket(remoteEndPoint.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
                _socket.ReceiveBufferSize = 2 * 1024 * 1024;
                _socket.SendBufferSize = 2 * 1024 * 1024;
                _socket.Connect(remoteEndPoint);
                _ = Task.Run(ReceiveLoopAsync);
                _ = Task.Run(TimeoutSweepLoopAsync);
            }

            public async Task<DnsMessage?> TrySendAsync(DnsMessage request, CancellationToken cancellationToken)
            {
                if (_disposeCts.IsCancellationRequested || !TryAllocateSlot(out var slot))
                {
                    return null;
                }

                var txid = slot.TxId;
                var rented = ArrayPool<byte>.Shared.Rent(512);
                int length;
                try
                {
                    if (!TryEncodeQuery(request, txid, rented, out length))
                    {
                        ReleaseSlot(slot);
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
                            ReleaseSlot(slot);
                            return null;
                        }
                    }
                }
                catch
                {
                    ReleaseSlot(slot);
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
                        var s = (PendingSlot)state!;
                        s.Owner.RemoveSlotIfActive(s);
                        s.Tcs.TrySetCanceled();
                    }, slot);
                }

                RentedResponse response = default;
                try
                {
                    response = await slot.Tcs.Task.ConfigureAwait(false);

                    // Fall back to TCP transport if upstream truncated the UDP response (TC=1).
                    if (response.Length >= 4 && (response.Buffer[2] & 0x02) != 0)
                    {
                        return null;
                    }

                    var parsed = DnsMessage.Parse(new ArraySegment<byte>(response.Buffer, 0, response.Length));
                    parsed.TransactionID = request.TransactionID;
                    DnsRecordHelper.PatchUtf8TxtRecordsFromWire(response.Buffer.AsSpan(0, response.Length), parsed);
                    return parsed;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    RemoveSlotIfActive(slot);
                    throw;
                }
                catch
                {
                    RemoveSlotIfActive(slot);
                    return null;
                }
                finally
                {
                    ctReg.Dispose();
                    if (response.Buffer is not null && response.Buffer.Length > 0)
                    {
                        ArrayPool<byte>.Shared.Return(response.Buffer);
                    }
                    else
                    {
                        slot.DrainBufferIfCompleted();
                    }
                }
            }

            private bool TryAllocateSlot(out PendingSlot slot)
            {
                var deadline = Environment.TickCount64 + _timeoutMs;
                for (var attempt = 0; attempt < 65536; attempt++)
                {
                    var candidate = unchecked((ushort)Interlocked.Increment(ref _nextTxId));
                    if (Volatile.Read(ref _slots[candidate]) is not null)
                    {
                        continue;
                    }

                    var fresh = new PendingSlot(this, candidate, deadline);
                    if (Interlocked.CompareExchange(ref _slots[candidate], fresh, null) is null)
                    {
                        Interlocked.Increment(ref _pendingCount);
                        slot = fresh;
                        return true;
                    }
                }

                slot = null!;
                return false;
            }

            private void RemoveSlotIfActive(PendingSlot slot)
            {
                if (Interlocked.CompareExchange(ref _slots[slot.TxId], null, slot) == slot)
                {
                    Interlocked.Decrement(ref _pendingCount);
                }
            }

            private void ReleaseSlot(PendingSlot slot)
            {
                RemoveSlotIfActive(slot);
                slot.DrainBufferIfCompleted();
            }

            private async Task TimeoutSweepLoopAsync()
            {
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
                try
                {
                    while (await timer.WaitForNextTickAsync(_disposeCts.Token).ConfigureAwait(false))
                    {
                        if (Volatile.Read(ref _pendingCount) == 0)
                        {
                            continue;
                        }

                        var now = Environment.TickCount64;
                        for (var i = 0; i < _slots.Length; i++)
                        {
                            var slot = Volatile.Read(ref _slots[i]);
                            if (slot is not null
                                && now >= slot.DeadlineTickMs
                                && Interlocked.CompareExchange(ref _slots[i], null, slot) == slot)
                            {
                                Interlocked.Decrement(ref _pendingCount);
                                slot.Tcs.TrySetException(new TimeoutException("Upstream UDP query timed out."));
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
                {
                    // Expected on dispose
                }
            }

            internal static bool TryEncodeQuery(DnsMessage request, ushort txid, byte[] buffer, out int totalLength)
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
                        var pending = Interlocked.Exchange(ref _slots[txid], null);
                        if (pending is not null)
                        {
                            Interlocked.Decrement(ref _pendingCount);
                            var pooledCopy = ArrayPool<byte>.Shared.Rent(received);
                            Buffer.BlockCopy(buffer, 0, pooledCopy, 0, received);
                            if (!pending.TryComplete(pooledCopy, received))
                            {
                                ArrayPool<byte>.Shared.Return(pooledCopy);
                            }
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
                    for (var i = 0; i < _slots.Length; i++)
                    {
                        var pending = Interlocked.Exchange(ref _slots[i], null);
                        if (pending is not null)
                        {
                            Interlocked.Decrement(ref _pendingCount);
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
