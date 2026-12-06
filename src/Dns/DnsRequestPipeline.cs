using Mendako.Scripts.Default.Dns;
using Mendako.Scripts.Interfaces;

namespace Mendako.Dns
{
    public class DnsRequestPipeline
    {
        public DnsScript? PipelineEnter { get; private set; }
        private readonly IServiceProvider serviceProvider;

        public DnsRequestPipeline(IServiceProvider provider, ILogger<DnsRequestPipeline> logger)
        {
            serviceProvider = provider;
            BuildPipeline().Wait();
        }

        public IReadOnlyList<DnsScript> GetNodes()
        {
            var nodes = new List<DnsScript>();
            var current = PipelineEnter;
            var visited = new HashSet<Guid>();
            while (current is not null && visited.Add(current.Id))
            {
                nodes.Add(current);
                current = current.Next;
            }
            return nodes;
        }

        private async Task BuildPipeline()
        {
            var qol = ActivatorUtilities.CreateInstance<QualityOfLifeScripts>(serviceProvider);
            await qol.Init().ConfigureAwait(false);

            var upstream = ActivatorUtilities.CreateInstance<DnsSimpleUpstream>(serviceProvider);
            await upstream.Init().ConfigureAwait(false);

            qol.Next = upstream;
            PipelineEnter = qol;
        }
    }
}
