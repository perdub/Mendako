using System.Net;

namespace Mendako.Scripts.Interfaces
{
    /// <summary>
    /// Shared handle contract for runtime-editable virtual lists (domain lists, IP lists).
    /// </summary>
    public interface IManagedListHandle
    {
        Guid Id { get; }

        string Name { get; }

        IReadOnlyList<string> GetEntries();

        ValueTask<bool> AddAsync(string entry, CancellationToken cancellationToken = default);

        ValueTask<bool> RemoveAsync(string entry, CancellationToken cancellationToken = default);

        /// <summary>
        /// Replaces all entries in this list in a single atomic database save and triggers a rebuild.
        /// </summary>
        ValueTask<int> ReplaceAllAsync(IEnumerable<string> entries, CancellationToken cancellationToken = default);
    }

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
    public interface IMendakoList : IManagedListHandle
    {
        int DomainCount { get; }
    }

    /// <summary>
    /// Provides scripts with fast IPv4/IPv6 membership checks and read/write access
    /// to Mendako virtual IP lists.
    /// </summary>
    public interface IIpListManager
    {
        IReadOnlyList<string> GetListNames();

        IMendakoIpList? GetList(string nameOrId);

        bool IsMatch(string nameOrId, IPAddress address);

        bool IsMatch(string nameOrId, string ip);
    }

    /// <summary>
    /// Handle to a single virtual IPv4/IPv6 list exposed to C# pipeline scripts.
    /// </summary>
    public interface IMendakoIpList : IManagedListHandle
    {
        int RangeCount { get; }

        bool Contains(IPAddress address);

        bool Contains(string ip);
    }
}
