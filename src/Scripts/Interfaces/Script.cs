using Mendako.Models;
using Mendako.Scripts.Attributes;

namespace Mendako.Scripts.Interfaces
{
    public abstract class Script : Item, IDisposable
    {
        public void Dispose() { }

        public virtual ValueTask Init() { return ValueTask.CompletedTask; }

        //todo: cache type
        public virtual string ScriptName() {
            return this.GetType().FullName;
        }       


    }
}
