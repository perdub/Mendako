using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using ARSoft.Tools.Net.Dns;

namespace Mendako.Services
{
    internal sealed class SniAwareTlsServerTransport(
        IPEndPoint bindEndPoint,
        SslServerAuthenticationOptions sslOptions,
        Action<TransportProtocol, IPEndPoint, string?> onSniObserved,
        Action<TransportProtocol, IPEndPoint> onConnectionClosed,
        int keepAliveMillis = 120_000) : IServerTransport
    {
        private readonly TcpListener _listener = new(bindEndPoint);
        private readonly ConcurrentDictionary<SniAwareTlsConnection, byte> _connections = new();
        private bool _closed;

        public ushort DefaultAllowedResponseSize => ushort.MaxValue;
        public bool SupportsMultipleResponses => false;
        public bool AllowTruncatedResponses => true;
        public TransportProtocol TransportProtocol => TransportProtocol.Tls;

        public void Bind()
        {
            if (bindEndPoint.Address.Equals(IPAddress.IPv6Any))
            {
                _listener.Server.DualMode = true;
            }

            _listener.Start();
        }

        public void Close()
        {
            _closed = true;
            try
            {
                _listener.Stop();
            }
            catch (SocketException)
            {
                // Ignore socket errors during shutdown
            }

            foreach (var conn in _connections.Keys)
            {
                conn.Dispose();
            }
            _connections.Clear();
        }

        public void Dispose()
        {
            Close();
            _listener.Dispose();
        }

        public async Task<IServerConnection?> AcceptConnectionAsync(CancellationToken token)
        {
            while (!_closed && !token.IsCancellationRequested)
            {
                try
                {
                    var tcpClient = await _listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                    var conn = new SniAwareTlsConnection(
                        this,
                        tcpClient,
                        sslOptions,
                        onSniObserved,
                        onConnectionClosed,
                        keepAliveMillis);
                    _connections.TryAdd(conn, 0);
                    return conn;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested || _closed)
                {
                    return null;
                }
                catch (ObjectDisposedException)
                {
                    return null;
                }
                catch (SocketException) when (_closed)
                {
                    return null;
                }
                catch (SocketException)
                {
                    // Transient accept error, continue accepting
                }
            }

            return null;
        }

        private sealed class SniAwareTlsConnection : IServerConnection
        {
            private readonly SniAwareTlsServerTransport _transport;
            private readonly TcpClient _tcpClient;
            private readonly SslServerAuthenticationOptions _sslOptions;
            private readonly Action<TransportProtocol, IPEndPoint, string?> _onSniObserved;
            private readonly Action<TransportProtocol, IPEndPoint> _onConnectionClosed;
            private readonly int _keepAliveMillis;
            private readonly SslStream _sslStream;
            private readonly SemaphoreSlim _sendLock = new(1, 1);
            private int _disposed;

            public SniAwareTlsConnection(
                SniAwareTlsServerTransport transport,
                TcpClient tcpClient,
                SslServerAuthenticationOptions sslOptions,
                Action<TransportProtocol, IPEndPoint, string?> onSniObserved,
                Action<TransportProtocol, IPEndPoint> onConnectionClosed,
                int keepAliveMillis)
            {
                _transport = transport;
                _tcpClient = tcpClient;
                _sslOptions = sslOptions;
                _onSniObserved = onSniObserved;
                _onConnectionClosed = onConnectionClosed;
                _keepAliveMillis = keepAliveMillis;

                RemoteEndPoint = (IPEndPoint?)tcpClient.Client.RemoteEndPoint
                    ?? new IPEndPoint(IPAddress.None, 0);
                LocalEndPoint = (IPEndPoint?)tcpClient.Client.LocalEndPoint
                    ?? new IPEndPoint(IPAddress.None, 0);

                _sslStream = new SslStream(tcpClient.GetStream(), leaveInnerStreamOpen: false);
            }

            public IServerTransport Transport => _transport;
            public IPEndPoint RemoteEndPoint { get; }
            public IPEndPoint LocalEndPoint { get; }
            public bool CanRead => Volatile.Read(ref _disposed) == 0 && _tcpClient.Connected;

            public async Task<bool> InitializeAsync(CancellationToken token)
            {
                try
                {
                    _tcpClient.NoDelay = true;
                    using var authCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    authCts.CancelAfter(Math.Clamp(_keepAliveMillis, 5_000, 120_000));
                    await _sslStream.AuthenticateAsServerAsync(_sslOptions, authCts.Token).ConfigureAwait(false);
                    _onSniObserved(TransportProtocol.Tls, RemoteEndPoint, _sslStream.TargetHostName);
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            public async Task<DnsReceivedRawPackage?> ReceiveAsync(CancellationToken token)
            {
                try
                {
                    var lenBuf = new byte[DnsRawPackage.LENGTH_HEADER_LENGTH];
                    var headerRead = await ReadExactAsync(_sslStream, lenBuf, token).ConfigureAwait(false);
                    if (headerRead < lenBuf.Length)
                    {
                        return null!;
                    }

                    var length = BinaryPrimitives.ReadUInt16BigEndian(lenBuf);
                    if (length == 0)
                    {
                        return null!;
                    }

                    var buffer = new byte[DnsRawPackage.LENGTH_HEADER_LENGTH + length];
                    lenBuf.CopyTo(buffer, 0);
                    var payloadRead = await ReadExactAsync(
                        _sslStream,
                        buffer.AsMemory(DnsRawPackage.LENGTH_HEADER_LENGTH, length),
                        token).ConfigureAwait(false);
                    if (payloadRead < length)
                    {
                        return null!;
                    }

                    return new DnsReceivedRawPackage(buffer, RemoteEndPoint, LocalEndPoint);
                }
                catch
                {
                    return null!;
                }
            }

            public async Task<bool> SendAsync(DnsRawPackage package, CancellationToken token)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }

                await _sendLock.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var segment = package.ToArraySegment(true);
                    await _sslStream.WriteAsync(segment.AsMemory(), token).ConfigureAwait(false);
                    await _sslStream.FlushAsync(token).ConfigureAwait(false);
                    return true;
                }
                catch
                {
                    return false;
                }
                finally
                {
                    _sendLock.Release();
                }
            }

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0)
                {
                    return;
                }

                _transport._connections.TryRemove(this, out _);
                _onConnectionClosed(TransportProtocol.Tls, RemoteEndPoint);
                _sendLock.Dispose();
                _sslStream.Dispose();
                _tcpClient.Dispose();
            }

            private static async Task<int> ReadExactAsync(Stream stream, Memory<byte> buffer, CancellationToken token)
            {
                var offset = 0;
                while (offset < buffer.Length)
                {
                    var read = await stream.ReadAsync(buffer[offset..], token)
                        .ConfigureAwait(false);
                    if (read == 0)
                    {
                        return offset;
                    }

                    offset += read;
                }

                return offset;
            }
        }
    }
}
