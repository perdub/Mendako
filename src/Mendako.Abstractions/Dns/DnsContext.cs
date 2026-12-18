using System.Buffers;
using System.Net;
using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;

namespace Mendako.Dns
{
    public class DnsContext
    {
        private static readonly Action<DnsContext, QueryReceivedEventArgs> CommitStandardResponse =
            static (ctx, args) =>
            {
                if (!ctx.SkipCasingRestore)
                {
                    DnsRecordHelper.RestoreQuestionCasing(ctx.Request, ctx.Response);
                }

                args.Response = ctx.Response;
            };

        private static readonly Action<DnsContext, QueryReceivedEventArgs> CommitPreEncodedResponse =
            static (ctx, args) =>
            {
                var buffer = ctx._preEncodedBuffer!;
                var length = ctx._preEncodedLength;
                ctx._preEncodedBuffer = null;
                ctx._preEncodedLength = 0;
                if (ctx.TransportProtocol == TransportProtocol.Https)
                {
                    buffer[DnsRawPackage.LENGTH_HEADER_LENGTH] = 0;
                    buffer[DnsRawPackage.LENGTH_HEADER_LENGTH + 1] = 0;
                }
                args.SetPreEncodedResponse(buffer, length, isPooledBuffer: true);
            };

        private string? _cachedDomain;
        private string? _cachedNormalizedDomain;
        private DomainName? _cachedQuestionName;
        private byte[]? _preEncodedBuffer;
        private int _preEncodedLength;
        private Action<DnsContext, QueryReceivedEventArgs> _commitResponse = CommitStandardResponse;

        public DnsMessage Request { get; set; }
        public DnsMessage Response { get; set; }

        public TransportProtocol TransportProtocol { get; private set; }
        public IPEndPoint RemoteEndpoint { get; private set; }

        public string? RequestHost { get; set; }
        public string? RequestToken { get; set; }
        public DnsClientIdentity? Client { get; set; }
        public bool HasAuthorizedClient => Client is { Enabled: true };

        public string? ResolutionSource { get; set; }
        public string? AppliedRule { get; set; }

        public bool SkipCasingRestore { get; set; }

        /// <summary>
        /// Indicates whether graph nodes may attach pre-encoded wire responses via <see cref="SetPreEncodedResponse"/>
        /// to bypass <see cref="DnsMessage"/> allocation and packet serialization.
        /// </summary>
        public bool CanUsePreEncodedResponse { get; private set; }

        public FilterVerdict Verdict { get; set; }

        /// <summary>
        /// Queried domain preserving the client's original 0x20 casing without trailing dot.
        /// </summary>
        public string Domain
        {
            get
            {
                var qName = Request?.Questions is { Count: > 0 } questions ? questions[0].Name : null;
                if (ReferenceEquals(qName, _cachedQuestionName) && _cachedDomain is not null)
                {
                    return _cachedDomain;
                }

                _cachedQuestionName = qName;
                _cachedDomain = qName?.ToString(false) ?? string.Empty;
                _cachedNormalizedDomain = null;
                return _cachedDomain;
            }
        }

        /// <summary>
        /// Lower-case normalized queried domain for case-insensitive matching and cache keys.
        /// </summary>
        public string NormalizedDomain
        {
            get
            {
                var domain = Domain;
                return _cachedNormalizedDomain ??= domain.ToLowerInvariant();
            }
        }


        public DnsContext()
        {
            
        }
        public DnsContext(QueryReceivedEventArgs query)
            : this(query, allowPreEncoded: false)
        {
        }

        internal DnsContext(QueryReceivedEventArgs query, bool allowPreEncoded, IPEndPoint? remoteEndpointOverride = null)
        {
            TransportProtocol = query.TransportProtocol;
            RemoteEndpoint = remoteEndpointOverride ?? query.RemoteEndpoint;
            Request = query.Query as DnsMessage;
            CanUsePreEncodedResponse = allowPreEncoded
                && Request is { RawPacketBytes.IsEmpty: false };
        }

        public bool HasPreEncodedResponse => _preEncodedBuffer is not null && _preEncodedLength >= 12;

        /// <summary>
        /// Provides mutable access to the active pre-encoded DNS wire payload (excluding the 2-byte length header).
        /// </summary>
        public bool TryGetPreEncodedPayload(out Span<byte> payload)
        {
            if (_preEncodedBuffer is not null && _preEncodedLength >= 12)
            {
                payload = _preEncodedBuffer.AsSpan(2, _preEncodedLength);
                return true;
            }

            payload = default;
            return false;
        }

        /// <summary>
        /// Attaches a pooled DNS wire response buffer (2-byte big-endian length header space at <c>[0..2]</c>
        /// followed by <paramref name="payloadLength"/> DNS wire bytes at <c>[2..2+payloadLength]</c>).
        /// </summary>
        public void SetPreEncodedResponse(byte[] bufferWithLengthHeader, int payloadLength)
        {
            ReleasePreEncodedBuffer();
            _preEncodedBuffer = bufferWithLengthHeader;
            _preEncodedLength = payloadLength;
            _commitResponse = CommitPreEncodedResponse;
        }

        internal void CommitResponse(QueryReceivedEventArgs eventArgs) => _commitResponse(this, eventArgs);

        private void ReleasePreEncodedBuffer()
        {
            var buffer = _preEncodedBuffer;
            if (buffer is not null)
            {
                _preEncodedBuffer = null;
                _preEncodedLength = 0;
                ArrayPool<byte>.Shared.Return(buffer);
            }

            _commitResponse = CommitStandardResponse;
        }

        internal void Reset(
            QueryReceivedEventArgs query,
            string? requestHost,
            string? requestToken,
            bool allowPreEncoded,
            IPEndPoint? remoteEndpointOverride = null)
        {
            ReleasePreEncodedBuffer();
            _cachedDomain = null;
            _cachedNormalizedDomain = null;
            _cachedQuestionName = null;
            Request = query.Query as DnsMessage;
            Response = null!;
            TransportProtocol = query.TransportProtocol;
            RemoteEndpoint = remoteEndpointOverride ?? query.RemoteEndpoint;
            RequestHost = requestHost;
            RequestToken = requestToken;
            Client = null;
            ResolutionSource = null;
            AppliedRule = null;
            SkipCasingRestore = false;
            CanUsePreEncodedResponse = allowPreEncoded
                && Request is { RawPacketBytes.IsEmpty: false };
            Verdict = default;
        }

        internal void Clear()
        {
            ReleasePreEncodedBuffer();
            _cachedDomain = null;
            _cachedNormalizedDomain = null;
            _cachedQuestionName = null;
            Request = null!;
            Response = null!;
            RemoteEndpoint = null!;
            RequestHost = null;
            RequestToken = null;
            Client = null;
            ResolutionSource = null;
            AppliedRule = null;
            SkipCasingRestore = false;
            CanUsePreEncodedResponse = false;
            Verdict = default;
        }

        public DnsMessage CreateResponse(ReturnCode returnCode = ReturnCode.NoError)
        {
            var response = Request?.CreateResponseInstance() ?? new DnsMessage();
            response.ReturnCode = returnCode;
            return response;
        }

        public void TcpUpgrade()
        {
            var response = CreateResponse(ReturnCode.NoError);
            response.IsTruncated = true;
            Response = response;
        }
    }
}
