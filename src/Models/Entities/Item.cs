namespace Mendako.Models
{
    public abstract class Item
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
        public bool IsDeleted { get; set; } = false;
    }
}
