using Mendako.Scripts.Attributes;

namespace Mendako.Scripts.Interfaces
{
    public interface IScript : IDisposable
    {
        ValueTask Init() { return ValueTask.CompletedTask; }

        //todo: cache type
        string ScriptName() {
            return this.GetType().FullName;
        }
        void IDisposable.Dispose()
        {

        }

    }
}
