using ARSoft.Tools.Net;
using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    /// <summary>
    /// Default fallback DNS node that returns an NXDOMAIN response with a TXT diagnostic message.
    /// </summary>
    [ScriptNode(Name = "Not Configured (NXDOMAIN)", Category = "Responses", Description = "Returns NXDOMAIN with a diagnostic TXT record and stops pipeline execution.")]
    public class DnsGraphNotConfigured : DnsScript
    {
        [Property(Name = "Message", Description = "TXT record message returned when graph is not configured.")]
        public string Message { get; set; } = "GraphNotConfiguredYet";

        public override ValueTask Process(DnsContext dnsContext, CancellationToken cancellationToken = default)
        {
            var response = dnsContext.CreateResponse(ReturnCode.NxDomain);

            var qName = dnsContext.Request.Questions.FirstOrDefault()?.Name ?? DomainName.Root;
            response.AnswerRecords.Add(new TxtRecord(qName, 0, Message));
            dnsContext.Response = response;

            return ValueTask.CompletedTask;
        }

        
    }
}
