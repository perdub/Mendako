using System.ComponentModel.DataAnnotations;

namespace Mendako.Models
{
    public class KeyValue : Item
    {
        [Key]
        public string Key { get; set; } = "key";
        public string? Value { get; set; }
    }
}
