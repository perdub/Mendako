namespace Mendako.Scripts.Interfaces
{
    /// <summary>
    /// Provides scripts with read/write access to Mendako virtual domain lists.
    /// Runtime modifications persist to SQLite and trigger a debounced atomic trie rebuild.
    /// </summary>
    public interface IListManager
    {
        IReadOnlyList<string> GetListNames();

        IMendakoList? GetList(string nameOrId);
    }

    /// <summary>
    /// Handle to a single virtual domain list exposed to C# pipeline scripts.
    /// </summary>
    public interface IMendakoList
    {
        Guid Id { get; }

        string Name { get; }

        int DomainCount { get; }

        IReadOnlyList<string> GetEntries();

        ValueTask<bool> AddAsync(string entry, CancellationToken cancellationToken = default);

        ValueTask<bool> RemoveAsync(string entry, CancellationToken cancellationToken = default);
    }
}
