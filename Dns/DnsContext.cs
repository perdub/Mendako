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


        public DnsContext()
        {
            
        }
        public DnsContext(QueryReceivedEventArgs query)
        {
            TransportProtocol = query.TransportProtocol;
            RemoteEndpoint = query.RemoteEndpoint;
            Request = query.Query as DnsMessage;

        }

        public void TcpUpgrade()
        {
            Response = new DnsMessage()
            {
                ReturnCode = ReturnCode.NoError,
                IsTruncated = true
            };
        }
    }
}
