namespace Mendako.Scripts.Interfaces
{
    public interface IScript : IDisposable
    {
        ValueTask Init();

        //todo: cache type
        string ScriptName() {
            return this.GetType().FullName;
        }
        void IDisposable.Dispose()
        {

        }
    }
}
