using System.ComponentModel.DataAnnotations.Schema;

namespace Mendako.Models
{
    [ComplexType]
    public class GraphObject
    {
        public Position Position { get; set; } = new Position();
        public string? VisibleName { get; set; }
        public string? Description { get; set; }
        public NodeColor? Color { get; set; }
    }
    [ComplexType]
    public class Position
    {
        public int X { get; set; }
        public int Y { get; set; }
    }
}
