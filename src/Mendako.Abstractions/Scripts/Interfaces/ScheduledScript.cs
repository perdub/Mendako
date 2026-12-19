namespace Mendako.Scripts.Interfaces
{
    /// <summary>
    /// Base class for custom C# background scripts executed on a cron schedule
    /// via the Scheduled Jobs menu (separate from the DNS packet pipeline).
    /// Inherits <see cref="GetHttpClient"/>, <see cref="ListManager"/>,
    /// <see cref="IpLists"/>, and <see cref="IpIntel"/> from <see cref="Script"/>.
    /// </summary>
    public abstract class ScheduledScript : Script
    {
        public abstract Task ExecuteAsync(CancellationToken cancellationToken = default);
    }
}
