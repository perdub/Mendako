using Mendako.Models;
using Mendako.Scripts;
using Mendako.Scripts.Source;
using Mendako.Utils;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Mendako
{
    public class AppContext : DbContext
    {
        public AppContext()
        {
        }

        public AppContext(DbContextOptions<AppContext> options) : base(options)
        {
        }

        public DbSet<KeyValue> Settings { get; set; }

        public DbSet<PipelineGraph> PipelineGraphs { get; set; }

        public DbSet<PipelineGraphVersion> PipelineGraphVersions { get; set; }

        public DbSet<ScriptInstance> ScriptInstances { get; set; }

        public DbSet<TlsCertificate> Certificates { get; set; }

        public DbSet<ScriptSource> ScriptSources { get; set; }

        public DbSet<LocalScriptSource> LocalScriptSources { get; set; }

        public DbSet<ScriptVersion> ScriptVersions { get; set; }

        public DbSet<DnsZone> DnsZones { get; set; }

        public DbSet<DnsRecord> DnsRecords { get; set; }

        public DbSet<DomainList> DomainLists { get; set; }

        public DbSet<IpList> IpLists { get; set; }

        public DbSet<ScheduledJob> ScheduledJobs { get; set; }

        public DbSet<DnsClientProfile> DnsClients { get; set; }

        public DbSet<SniRoute> SniRoutes { get; set; }

        public DbSet<NetworkTunnel> NetworkTunnels { get; set; }

        public DbSet<HostNetworkInterface> NetworkInterfaces { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<PipelineGraph>(entity =>
            {
                entity.HasIndex(graph => graph.Name).IsUnique();

                entity.HasMany(graph => graph.ScriptInstances)
                    .WithOne(instance => instance.PipelineGraph)
                    .HasForeignKey(instance => instance.PipelineGraphId)
                    .OnDelete(DeleteBehavior.Cascade);

                entity.HasMany(graph => graph.Versions)
                    .WithOne(version => version.PipelineGraph)
                    .HasForeignKey(version => version.PipelineGraphId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<PipelineGraphVersion>(entity =>
            {
                entity.HasIndex(version => new { version.PipelineGraphId, version.VersionNumber }).IsUnique();
            });

            modelBuilder.Entity<ScriptInstance>(entity =>
            {
                entity.ComplexProperty(instance => instance.graphObject, graph =>
                {
                    graph.Property(g => g.Color)
                        .HasConversion(
                            color => color.HasValue ? (int)color.Value.Value : (int?)null,
                            value => value.HasValue ? new NodeColor((uint)value.Value) : null);
                });
            });

            modelBuilder.Entity<ScriptSource>(entity =>
            {
                entity.HasIndex(source => source.ScriptName).IsUnique();

                entity.HasMany(source => source.Versions)
                    .WithOne(version => version.ScriptSource)
                    .HasForeignKey(version => version.ScriptSourceId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<ScriptVersion>(entity =>
            {
                entity.HasIndex(version => new { version.ScriptSourceId, version.VersionNumber }).IsUnique();
            });

            modelBuilder.Entity<DnsZone>(entity =>
            {
                entity.HasIndex(zone => zone.Name).IsUnique();

                entity.HasMany(zone => zone.Records)
                    .WithOne(record => record.DnsZone)
                    .HasForeignKey(record => record.DnsZoneId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<DnsRecord>(entity =>
            {
                entity.HasIndex(record => new { record.DnsZoneId, record.Name, record.Type });
            });

            modelBuilder.Entity<DomainList>(entity =>
            {
                entity.HasIndex(list => list.Name).IsUnique();
            });

            modelBuilder.Entity<IpList>(entity =>
            {
                entity.HasIndex(list => list.Name).IsUnique();
            });

            modelBuilder.Entity<ScheduledJob>(entity =>
            {
                entity.HasIndex(job => job.Name).IsUnique();
            });

            modelBuilder.Entity<DnsClientProfile>(entity =>
            {
                entity.HasIndex(client => client.Name).IsUnique();
            });

            modelBuilder.Entity<SniRoute>(entity =>
            {
                entity.HasIndex(route => route.Priority);
                entity.HasIndex(route => route.DomainListId);
            });

            modelBuilder.Entity<NetworkTunnel>(entity =>
            {
                entity.HasIndex(tunnel => new { tunnel.ListenAddress, tunnel.ListenPort });
            });

            modelBuilder.Entity<HostNetworkInterface>(entity =>
            {
                entity.HasIndex(nic => new { nic.NodeName, nic.InterfaceId }).IsUnique();
            });
        }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder.ConfigureWarnings(warnings => warnings.Log(
                (RelationalEventId.CommandCreating, LogLevel.Debug),
                (RelationalEventId.CommandCreated, LogLevel.Debug),
                (RelationalEventId.CommandInitialized, LogLevel.Debug),
                (RelationalEventId.CommandExecuting, LogLevel.Debug),
                (RelationalEventId.CommandExecuted, LogLevel.Debug)));

            if (!optionsBuilder.IsConfigured)
            {
                Directory.CreateDirectory(AppPaths.DataDirectory);
                optionsBuilder.UseSqlite($"Data Source={AppPaths.DatabasePath}");
            }
        }
    }
}
