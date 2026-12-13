using Mendako.Models;
using Mendako.Scripts;
using Mendako.Utils;
using Microsoft.EntityFrameworkCore;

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

        public DbSet<ScriptInstance> ScriptInstances { get; set; }

        public DbSet<TlsCertificate> Certificates { get; set; }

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
        }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            if (!optionsBuilder.IsConfigured)
            {
                Directory.CreateDirectory(AppPaths.DataDirectory);
                optionsBuilder.UseSqlite($"Data Source={AppPaths.DatabasePath}");
            }
        }
    }
}
