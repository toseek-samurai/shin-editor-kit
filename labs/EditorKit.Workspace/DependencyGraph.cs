using System.Collections.Immutable;

namespace EditorKit.Workspace;

/// <summary>One immutable view of directed dependencies. An edge means source uses target.</summary>
public sealed class DependencyGraph<T> where T : notnull
{
    private readonly Dictionary<T, ImmutableHashSet<T>> uses;
    private readonly Dictionary<T, ImmutableHashSet<T>> consumers;

    public DependencyGraph(IEnumerable<T> nodes, Func<T, IEnumerable<T>> dependencies)
    {
        uses = nodes.Distinct().ToDictionary(n => n, n => dependencies(n).ToImmutableHashSet());
        var reverse = new Dictionary<T, ImmutableHashSet<T>.Builder>();
        foreach (var (source, targets) in uses)
            foreach (var target in targets)
            {
                if (!reverse.TryGetValue(target, out var set))
                    reverse.Add(target, set = ImmutableHashSet.CreateBuilder<T>());
                set.Add(source);
            }
        consumers = reverse.ToDictionary(pair => pair.Key, pair => pair.Value.ToImmutable());
    }

    public ImmutableHashSet<T> this[T node] => uses.GetValueOrDefault(node, ImmutableHashSet<T>.Empty);
    public ImmutableHashSet<T> UsedBy(T node) => consumers.GetValueOrDefault(node, ImmutableHashSet<T>.Empty);

    /// <summary>Minimum positive distance, excluding the starting node even for circular references.</summary>
    public IReadOnlyDictionary<T, int> Distances(T node, bool reverse = false) => Traverse(node, reverse).Distances;

    public DependencyTraversal<T> Traverse(T node, bool reverse = false)
    {
        Dictionary<T, int> result = new() { [node] = 0 };
        Dictionary<T, T> parent = [];
        var queue = new Queue<T>();
        queue.Enqueue(node);
        while (queue.TryDequeue(out var current))
            foreach (var neighbor in reverse ? UsedBy(current) : this[current])
                if (result.TryAdd(neighbor, result[current] + 1))
                {
                    parent.Add(neighbor, current);
                    queue.Enqueue(neighbor);
                }
        result.Remove(node);
        return new(result, parent, reverse);
    }

    public bool IsCyclic(T node)
    {
        var incoming = UsedBy(node);
        return incoming.Contains(node) || incoming.Count != 0 && Distances(node).Keys.Any(incoming.Contains);
    }
}

/// <summary>One breadth-first tree. Paths always run from caller to dependency, even for reverse searches.</summary>
public sealed class DependencyTraversal<T> where T : notnull
{
    private readonly Dictionary<T, T> parent;
    private readonly bool reverse;
    public IReadOnlyDictionary<T, int> Distances { get; }

    internal DependencyTraversal(Dictionary<T, int> distances, Dictionary<T, T> parent, bool reverse)
    {
        Distances = distances.AsReadOnly();
        this.parent = parent;
        this.reverse = reverse;
    }

    public ImmutableArray<T> PathTo(T target)
    {
        if (!Distances.TryGetValue(target, out int distance)) return [];
        var result = ImmutableArray.CreateBuilder<T>(distance + 1);
        result.Add(target);
        while (parent.TryGetValue(target, out var predecessor))
        {
            result.Add(predecessor);
            target = predecessor;
        }
        if (!reverse) result.Reverse();
        return result.MoveToImmutable();
    }
}
