using ARSoft.Tools.Net.Dns;
using Mendako.Dns;
using Mendako.Scripts.Attributes;
using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts.Default.Dns
{
    /// <summary>
    /// Runtime placeholder node created when a graph references a user script type
    /// that is not currently compiled or loaded. Preserves original type metadata,
    /// serialized properties, and outgoing link until the script is restored.
    /// </summary>
    public class MissingScriptPlaceholder : DnsScript
    {
        public string MissingFullName { get; set; } = string.Empty;

        public string RawSerializedValues { get; set; } = string.Empty;

        [Property(Name = "Next", Description = "Preserved next node link while this script is unavailable.")]
        public new DnsScript? Next { get; set; }

        public override ValueTask Process(DnsContext dnsContext)
        {
            var response = dnsContext.Request.CreateResponseInstance() ?? new DnsMessage();
            response.ReturnCode = ReturnCode.ServerFailure;
            dnsContext.Response = response;
            return ValueTask.CompletedTask;
        }
    }
}
