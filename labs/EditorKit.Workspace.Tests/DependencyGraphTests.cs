namespace EditorKit.Workspace.Tests;

public sealed class DependencyGraphTests
{
    [Fact]
    public void BothDirectionsGiveTheShortestCallerToDependencyPathEvenInCycles()
    {
        var graph = new DependencyGraph<int>([1, 2, 3, 4, 5], n => n switch
        {
            1 => [2, 2, 4],
            2 => [3],
            3 => [1],
            4 => [2],
            _ => [5]
        });
        var forward = graph.Traverse(1);
        var reverse = graph.Traverse(3, reverse: true);
        Assert.Equal([1, 2, 3], forward.PathTo(3).ToArray());
        Assert.Equal([1, 2, 3], reverse.PathTo(1).ToArray());
        Assert.Empty(forward.PathTo(1));
        Assert.Empty(forward.PathTo(5));
        Assert.True(graph.IsCyclic(5));
        Assert.Empty(graph.Distances(5));
    }
}
