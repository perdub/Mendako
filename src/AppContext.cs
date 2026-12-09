using Mendako.Models;
using Mendako.Scripts;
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

        public DbSet<ScriptInstance> ScriptInstances { get; set; }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            if (!optionsBuilder.IsConfigured)
            {
                optionsBuilder.UseSqlite("Data Source=app.db");
            }
        }
    }
}
