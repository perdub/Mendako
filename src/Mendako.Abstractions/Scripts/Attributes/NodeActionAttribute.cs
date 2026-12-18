namespace Mendako.Scripts.Attributes
{
    [System.AttributeUsage(AttributeTargets.Method, Inherited = true, AllowMultiple = false)]
    public sealed class NodeActionAttribute : Attribute
    {
        public string? Label { get; set; }
        public string? Description { get; set; }
        public bool Confirm { get; set; } = false;
    }
}
