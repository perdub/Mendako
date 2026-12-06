using Mendako.Models;
using Microsoft.EntityFrameworkCore;

namespace Mendako
{
    public class AppContext : DbContext
    {
        public DbSet<KeyValue> Settings { get; set; }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            optionsBuilder.UseSqlite("Data Source=app.db");
        }
    }
}
