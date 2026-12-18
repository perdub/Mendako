using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using ARSoft.Tools.Net.Dns;

namespace Mendako.Services
{
    internal sealed class SniAwareTlsServerTransport : TcpServerTransportBase<SniAwareTlsServerTransport>
    {
        private readonly SslServerAuthenticationOptions _sslOptions;
        private readonly Action<TransportProtocol, IPEndPoint, string?> _onSniObserved;
        private readonly Action<TransportProtocol, IPEndPoint> _onConnectionClosed;

        public SniAwareTlsServerTransport(
            IPEndPoint bindEndPoint,
            SslServerAuthenticationOptions sslOptions,
            Action<TransportProtocol, IPEndPoint, string?> onSniObserved,
            Action<TransportProtocol, IPEndPoint> onConnectionClosed,
            int keepAliveMillis = 120_000)
            : base(bindEndPoint, timeout: 5_000, keepAlive: keepAliveMillis)
        {
            _sslOptions = sslOptions;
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

            protected override async Task<Stream?> GetStreamFromClientAsync(CancellationToken token)
            {
                var sslStream = new SslStream(Client.GetStream(), leaveInnerStreamOpen: false);
                try
                {
                    using var authCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    authCts.CancelAfter(Math.Clamp(TransportInternal.KeepAlive, 5_000, 120_000));
                    await sslStream.AuthenticateAsServerAsync(TransportInternal._sslOptions, authCts.Token).ConfigureAwait(false);
                    TransportInternal._onSniObserved(TransportProtocol.Tls, RemoteEndPoint, sslStream.TargetHostName);
                    return sslStream;
                }
                catch
                {
                    sslStream.Dispose();
                    return null;
                }
            }

            void IDisposable.Dispose()
            {
                if (Interlocked.Exchange(ref _closedNotified, 1) == 0)
                {
                    TransportInternal._onConnectionClosed(TransportProtocol.Tls, RemoteEndPoint);
                }

                base.Dispose();
            }
        }
    }
}
