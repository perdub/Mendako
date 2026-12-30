using System.Diagnostics;
using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using ARSoft.Tools.Net.Dns;

namespace Mendako.Services
{
    internal sealed class SniAwareTlsServerTransport : TcpServerTransportBase<SniAwareTlsServerTransport>
    {
        private readonly ILogger _logger;
        private long _nextWarning;
        private int _suppressed;

        private void ReportHandshakeFailure(Exception error, IPEndPoint remote, string? sni, string? thumbprint, long started)
        {
            // Bound warning volume on public listeners. Debug still records each failure.
            var now = Environment.TickCount64;
            var next = Volatile.Read(ref _nextWarning);
            var warn = now >= next && Interlocked.CompareExchange(ref _nextWarning, now + 1000, next) == next;
            var count = warn ? Interlocked.Exchange(ref _suppressed, 0) : Interlocked.Increment(ref _suppressed);
            _logger.Log(warn ? LogLevel.Warning : LogLevel.Debug, error,
                "DoT handshake failed {Remote} SNI {Sni} certificate {Thumbprint} after {ElapsedMs} ms ({Reason}), suppressed warnings {Suppressed}",
                remote, sni, thumbprint, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                error is OperationCanceledException ? "timeout" : error.GetType().Name, count);
        }

        private readonly Func<string?, IPAddress?, SslStreamCertificateContext?> _selectCertificateContext;
        private readonly Action<TransportProtocol, IPEndPoint, string?> _onSniObserved;
        private readonly Action<TransportProtocol, IPEndPoint> _onConnectionClosed;

        public SniAwareTlsServerTransport(
            IPEndPoint bindEndPoint,
            Func<string?, IPAddress?, SslStreamCertificateContext?> selectCertificateContext,
            Action<TransportProtocol, IPEndPoint, string?> onSniObserved,
            Action<TransportProtocol, IPEndPoint> onConnectionClosed,
            ILogger logger,
            int keepAliveMillis = 120_000)
            : base(bindEndPoint, timeout: 10_000, keepAlive: keepAliveMillis)
        {
            _logger = logger;
            _selectCertificateContext = selectCertificateContext;
            _onSniObserved = onSniObserved;
            _onConnectionClosed = onConnectionClosed;
        }

        public override TransportProtocol TransportProtocol => TransportProtocol.Tls;

        protected override TcpServerConnectionBase CreateConnection(TcpClient client, CancellationToken token)
        {
            return new SniAwareTlsConnection(this, client);
        }

        private sealed class SniAwareTlsConnection(
            SniAwareTlsServerTransport transport,
            TcpClient client) : TcpServerConnectionBase(transport, client), IDisposable
        {
            private int _closedNotified;
            private readonly long _started = Stopwatch.GetTimestamp();
            private string? _sni;
            private string? _thumbprint;

            protected override async Task<Stream?> GetStreamFromClientAsync(CancellationToken token)
            {
                var sslStream = new SslStream(Client.GetStream(), leaveInnerStreamOpen: false);
                try
                {
                    using var authCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    authCts.CancelAfter(TimeSpan.FromSeconds(10));
                    var localIp = (Client.Client.LocalEndPoint as IPEndPoint)?.Address;

                    // Send full certificate chain (leaf + intermediates) via ServerCertificateContext
                    // so strict TLS clients such as Android Private DNS validate DoT on port 853.
                    await sslStream.AuthenticateAsServerAsync(
                        (_, clientHelloInfo, _, _) =>
                        {
                            _sni = clientHelloInfo.ServerName;
                            var sslContext = TransportInternal._selectCertificateContext(_sni, localIp);
                            _thumbprint = sslContext?.TargetCertificate.Thumbprint;
                            if (sslContext is null)
                                throw new System.Security.Authentication.AuthenticationException("No DoT certificate available.");
                            return ValueTask.FromResult(new SslServerAuthenticationOptions
                            {
                                ServerCertificateContext = sslContext,
                            });
                        },
                        state: null,
                        authCts.Token).ConfigureAwait(false);

                    TransportInternal._onSniObserved(TransportProtocol.Tls, RemoteEndPoint, sslStream.TargetHostName);
                    TransportInternal._logger.LogDebug(
                        "DoT connected {Remote} SNI {Sni} TLS {Protocol} certificate {Thumbprint} in {ElapsedMs} ms",
                        RemoteEndPoint, _sni, sslStream.SslProtocol, _thumbprint, Stopwatch.GetElapsedTime(_started).TotalMilliseconds);
                    return sslStream;
                }
                catch (Exception ex)
                {
                    if (!token.IsCancellationRequested)
                    {
                        TransportInternal.ReportHandshakeFailure(ex, RemoteEndPoint, _sni, _thumbprint, _started);
                    }
                    sslStream.Dispose();
                    return null;
                }
            }

            void IDisposable.Dispose()
            {
                if (Interlocked.Exchange(ref _closedNotified, 1) == 0)
                {
                    TransportInternal._logger.LogDebug("DoT closed {Remote} SNI {Sni} lifetime {ElapsedMs} ms",
                        RemoteEndPoint, _sni, Stopwatch.GetElapsedTime(_started).TotalMilliseconds);
                    TransportInternal._onConnectionClosed(TransportProtocol.Tls, RemoteEndPoint);
                }

                base.Dispose();
            }
        }
    }
}
