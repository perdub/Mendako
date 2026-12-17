using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;
using System.Net;

namespace Mendako.Dns
{
    public class DnsContext
    {
        private string? _cachedDomain;
        private string? _cachedNormalizedDomain;
        private DomainName? _cachedQuestionName;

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
                _cachedDomain = qName?.ToString().TrimEnd('.') ?? string.Empty;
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
        {
            TransportProtocol = query.TransportProtocol;
            RemoteEndpoint = query.RemoteEndpoint;
            Request = query.Query as DnsMessage;

        }

        internal void Reset(QueryReceivedEventArgs query, string? requestHost, string? requestToken)
        {
            _cachedDomain = null;
            _cachedNormalizedDomain = null;
            _cachedQuestionName = null;
            Request = query.Query as DnsMessage;
            Response = null!;
            TransportProtocol = query.TransportProtocol;
            RemoteEndpoint = query.RemoteEndpoint;
            RequestHost = requestHost;
            RequestToken = requestToken;
            Client = null;
            ResolutionSource = null;
            AppliedRule = null;
            SkipCasingRestore = false;
            Verdict = default;
        }

        internal void Clear()
        {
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
