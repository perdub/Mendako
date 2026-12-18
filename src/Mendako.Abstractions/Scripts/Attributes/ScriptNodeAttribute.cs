namespace Mendako.Scripts.Attributes
{
    [AttributeUsage(AttributeTargets.Class, Inherited = false, AllowMultiple = false)]
    public sealed class ScriptNodeAttribute : Attribute
    {
        public string? Name { get; set; }

        public string? Category { get; set; }

        public string? Description { get; set; }
    }
}
