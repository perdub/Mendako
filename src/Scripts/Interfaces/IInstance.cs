namespace Mendako.Scripts.Interfaces
{
    public interface IInstance<out T>
    {
        T GetInstanceId();
    }
}
