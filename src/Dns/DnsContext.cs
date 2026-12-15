using ARSoft.Tools.Net.Dns;
using System.Net;

namespace Mendako.Dns
{
    public class DnsContext
    {
        public DnsMessage Request { get; set; }
        public DnsMessage Response { get; set; }

        public TransportProtocol TransportProtocol { get; private set; }
        public IPEndPoint RemoteEndpoint { get; private set; }

        public string? RequestHost { get; set; }
        public string? RequestToken { get; set; }
        public DnsClientIdentity? Client { get; set; }
        public bool HasAuthorizedClient => Client is { Enabled: true };

        public FilterVerdict Verdict { get; set; }

        /// <summary>
        /// Queried domain preserving the client's original 0x20 casing without trailing dot.
        /// </summary>
        public string Domain => Request?.Questions.FirstOrDefault()?.Name.ToString().TrimEnd('.') ?? string.Empty;

        /// <summary>
        /// Lower-case normalized queried domain for case-insensitive matching and cache keys.
        /// </summary>
        public string NormalizedDomain => Domain.ToLowerInvariant();


        public DnsContext()
        {
            
        }
        public DnsContext(QueryReceivedEventArgs query)
        {
            TransportProtocol = query.TransportProtocol;
            RemoteEndpoint = query.RemoteEndpoint;
            Request = query.Query as DnsMessage;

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
