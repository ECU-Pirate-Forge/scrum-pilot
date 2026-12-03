using ScrumPilot.Shared.Models;

namespace ScrumPilot.FluentWeb.Components.DependencyChart;

internal sealed record DependencySvgNode(int Id, DependencyGraphNodeDto? Data, int X, int Y);
internal sealed record DependencySvgEdge(DependencySvgNode Source, DependencySvgNode Target);
internal sealed record DependencySvgGroup(string Label, int X, int Y, int Height);

internal sealed class DependencySvgLayout
{
    public const int NodeWidth = 210;
    public const int NodeHeight = 38;
    public IReadOnlyList<DependencySvgNode> Nodes { get; private init; } = [];
    public IReadOnlyList<DependencySvgEdge> Edges { get; private init; } = [];
    public IReadOnlyList<DependencySvgGroup> Groups { get; private init; } = [];
    public int Width { get; private init; }
    public int Height { get; private init; }

    public static DependencySvgLayout Create(IReadOnlyCollection<DependencyGraphNodeDto> nodes,
        IEnumerable<DependencyGraphEdgeDto> edges)
    {
        var byId = nodes.ToDictionary(node => node.Item.PbiId);
        var relevantEdges = edges.Where(edge => byId.ContainsKey(edge.DependentId))
            .Distinct().ToArray();
        var ids = byId.Keys.Concat(relevantEdges.Select(edge => edge.PrerequisiteId)).Distinct().Order().ToArray();
        var outgoing = ids.ToDictionary(id => id, _ => new List<int>());
        var incoming = ids.ToDictionary(id => id, _ => 0);
        var columns = ids.ToDictionary(id => id, _ => 0);
        foreach (var edge in relevantEdges)
        {
            outgoing[edge.PrerequisiteId].Add(edge.DependentId);
            incoming[edge.DependentId]++;
        }

        var ready = new PriorityQueue<int, int>();
        foreach (var id in ids.Where(id => incoming[id] == 0)) ready.Enqueue(id, id);
        while (ready.TryDequeue(out var id, out _))
        {
            foreach (var dependent in outgoing[id])
            {
                columns[dependent] = Math.Max(columns[dependent], columns[id] + 1);
                if (--incoming[dependent] == 0) ready.Enqueue(dependent, dependent);
            }
        }

        string Group(int id)
        {
            if (!byId.TryGetValue(id, out var node)) return "Unresolved prerequisites";
            var item = node.Item;
            if (item.ParentStoryId.HasValue)
                return node.ParentStoryNumber is int parent
                    ? $"Tasks for {(node.ParentWorkType == PbiType.Bug ? "bug" : "story")} #{parent}" : "Parent work tasks";
            return item.ProblemStatementId.HasValue
                ? node.ProblemNumber is int problem ? $"Problem #{problem}" : "Problem work"
                : "Other work";
        }

        var positions = new Dictionary<int, DependencySvgNode>();
        var groups = new List<DependencySvgGroup>();
        var maximumRows = 0;
        foreach (var column in ids.GroupBy(id => columns[id]).OrderBy(group => group.Key))
        {
            var row = 0;
            foreach (var group in column.GroupBy(Group).OrderBy(group => group.Key, StringComparer.Ordinal))
            {
                var start = row;
                foreach (var id in group.Order())
                {
                    positions[id] = new(id, byId.GetValueOrDefault(id), 36 + column.Key * 280, 52 + row * 64);
                    row++;
                }
                groups.Add(new(group.Key, 28 + column.Key * 280, 28 + start * 64, (row - start) * 64));
            }
            maximumRows = Math.Max(maximumRows, row);
        }
        return new()
        {
            Nodes = ids.Select(id => positions[id]).ToArray(),
            Edges = relevantEdges.Select(edge => new DependencySvgEdge(
                positions[edge.PrerequisiteId], positions[edge.DependentId])).ToArray(),
            Groups = groups,
            Width = Math.Max(280, 56 + (columns.Values.DefaultIfEmpty(0).Max() + 1) * 280),
            Height = Math.Max(100, 44 + maximumRows * 64)
        };
    }

    public static string Path(DependencySvgEdge edge)
    {
        var startX = edge.Source.X + NodeWidth;
        var startY = edge.Source.Y + NodeHeight / 2;
        var endX = edge.Target.X;
        var endY = edge.Target.Y + NodeHeight / 2;
        var distance = Math.Max(24, (endX - startX) / 2);
        return $"M{startX},{startY} C{startX + distance},{startY} {endX - distance},{endY} {endX},{endY}";
    }
}
