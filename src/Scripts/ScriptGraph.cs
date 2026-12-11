using Mendako.Scripts.Interfaces;

namespace Mendako.Scripts
{
    public class ScriptGraph<T> where T : Script
    {
        public Guid Id { get; set; } = Guid.NewGuid();

        public string Name { get; set; } = string.Empty;

        public string Hash { get; set; } = string.Empty;

        public T? Enter { get; set; }

        public List<ScriptInstance> Instances { get; set; } = new List<ScriptInstance>();

        public ScriptGraph()
        {
        }

        public ScriptGraph(T? enter, IEnumerable<ScriptInstance>? instances = null)
        {
            Enter = enter;
            if (instances is not null)
            {
                Instances = instances.ToList();
            }
        }

        public ScriptGraph(string name, T? enter = null, IEnumerable<ScriptInstance>? instances = null, Guid? id = null)
            : this(enter, instances)
        {
            Name = name;
            if (id.HasValue)
            {
                Id = id.Value;
            }
        }

        /// <summary>
        /// Returns all distinct nodes reachable from <see cref="Enter"/> across all script-typed properties.
        /// </summary>
        public IReadOnlyList<T> GetReachableNodes()
        {
            if (Enter is null)
            {
                return [];
            }

            var visited = new HashSet<Guid>();
            var queue = new Queue<T>();
            var nodes = new List<T>();

            if (visited.Add(Enter.Id))
            {
                queue.Enqueue(Enter);
            }

            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                nodes.Add(current);

                foreach (var prop in ScriptManager<T>.GetScriptProperties(current.GetType()).Where(ScriptManager<T>.IsScriptLinkProperty))
                {
                    if (prop.GetValue(current) is T next && visited.Add(next.Id))
                    {
                        queue.Enqueue(next);
                    }
                }
            }

            return nodes;
        }

        /// <summary>
        /// Returns all distinct hydrated script nodes currently attached to <see cref="Instances"/>.
        /// </summary>
        public IReadOnlyList<T> GetAllNodes()
        {
            return Instances
                .Select(instance => instance.Script)
                .OfType<T>()
                .DistinctBy(script => script.Id)
                .ToList();
        }
    }
}
