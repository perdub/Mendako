namespace Mendako.Scripts.Attributes
{
    [System.AttributeUsage(AttributeTargets.Property, Inherited = true, AllowMultiple = false)]
    public sealed class PropertyAttribute : Attribute
    {
        public string? Name { get; set; }
        public string? Description { get; set; }
        public bool ReadOnly { get; set; } = false;
        public bool Hidden { get; set; } = false;
        public string? OptionSource { get; set; }
        public bool ShowOnNode { get; set; } = false;
        public bool Live { get; set; } = false;
    }
}
