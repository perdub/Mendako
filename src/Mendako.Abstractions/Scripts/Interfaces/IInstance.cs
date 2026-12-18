namespace Mendako.Scripts.Interfaces
{
    public interface IInstance<out T>
    {
        T GetInstanceId();
    }

    public interface IMissingScript
    {
        string MissingFullName { get; }
        string RawSerializedValues { get; }
    }

    public interface IPipelineEntryScript
    {
    }

    public interface IScriptSerializationManager<T> where T : Script
    {
        string SerializeScript(T instance);
        T DeserializeScript(string fullName, string value);
    }
}
