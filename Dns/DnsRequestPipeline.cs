using Mendako.Scripts.Default.Dns;
using Mendako.Scripts.Interfaces;

namespace Mendako.Dns
{
    public class DnsRequestPipeline
    {
        public IDnsScript PipelineEnter { get; private set; }
        private readonly IServiceProvider serviceProvider;

        public DnsRequestPipeline(IServiceProvider provider, ILogger<DnsRequestPipeline> logger)
        {
            serviceProvider = provider;
            BuildPipeline().Wait();

        }

        private async Task BuildPipeline()
        {
            var upstream = ActivatorUtilities.CreateInstance<DnsSimpleUpstream>(serviceProvider);
            await upstream.Init().ConfigureAwait(false);
            PipelineEnter = upstream;
        }
    }
}
