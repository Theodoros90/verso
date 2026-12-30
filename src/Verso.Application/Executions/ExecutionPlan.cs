using Verso.Application.Workflows;
using Verso.Domain.Executions;

namespace Verso.Application.Executions;

/// <summary>
/// How a published (validated) workflow definition runs: steps in run order, and which node follows an output port.
/// A node's handler chooses one output port and each port has at most one edge, so a run follows one path, except after a Parallel branches step, which runs its two paths one after the other (ADR 0009).
/// </summary>
public sealed class ExecutionPlan
{
    private readonly Dictionary<(string Node, string Port), string> _next;

    private ExecutionPlan(ParsedDefinition definition, IReadOnlyList<WorkflowNode> triggers, IReadOnlyList<WorkflowNode> ordered, IReadOnlyList<LoopInfo> loops)
    {
        Definition = definition;
        Triggers = triggers;
        Ordered = ordered;
        Loops = loops;
        _next = definition.Edges
            .GroupBy(e => (e.Source, e.SourcePort))
            .ToDictionary(g => g.Key, g => g.First().Target);
    }

    public ParsedDefinition Definition { get; }

    /// <summary>The input steps, in definition order: one or more, also several of one type (ADR 0055, ADR 0095). A run starts at one of them.</summary>
    public IReadOnlyList<WorkflowNode> Triggers { get; }

    /// <summary>All nodes, topologically sorted (ties keep definition order). Used as the step sequence.</summary>
    public IReadOnlyList<WorkflowNode> Ordered { get; }

    /// <summary>The For each loops. A step in a loop is created for item 1; the other items add their rows as they run.</summary>
    public IReadOnlyList<LoopInfo> Loops { get; }

    /// <summary>
    /// The step rows of a run that starts at <paramref name="start"/>: every node except the other inputs (ADR 0055), so a run has exactly one input row
    /// and <see cref="StartOf"/> finds it again.
    /// </summary>
    public IReadOnlyList<PlannedStep> StepsFrom(WorkflowNode start)
    {
        ArgumentNullException.ThrowIfNull(start);
        return [.. Ordered
            .Where(n => n.Id == start.Id || !Triggers.Any(t => t.Id == n.Id))
            .Select(n => new PlannedStep(n.Id, n.Type, n.Title, Loops.Any(l => l.Body.Contains(n.Id)) ? 1 : 0))];
    }

    /// <summary>The input a run started at: the one input it has a step row for (ADR 0055). A run submitted before several inputs existed had one input, and its row.</summary>
    public WorkflowNode StartOf(IEnumerable<string> stepNodeIds)
    {
        var ids = stepNodeIds.ToHashSet(StringComparer.Ordinal);
        return Triggers.Where(t => ids.Contains(t.Id)).ToList() is [var start]
            ? start
            : throw new InvalidOperationException("The run doesn't have exactly one input step; every run is submitted with one.");
    }

    /// <summary>The input of type <paramref name="type"/> with node id <paramref name="nodeId"/>; else the only input of that type; else null (none, or several).</summary>
    public WorkflowNode? TriggerOfType(string type, string? nodeId = null)
    {
        var typed = Triggers.Where(t => t.Type == type).ToList();
        return typed.Find(t => t.Id == nodeId) ?? (typed is [var only] ? only : null);
    }

    public WorkflowNode Node(string id) => Ordered.Single(n => n.Id == id);

    /// <summary>The node connected to <paramref name="port"/> of <paramref name="nodeId"/>, or null at the end of a path.</summary>
    public WorkflowNode? Next(string nodeId, string port) =>
        _next.TryGetValue((nodeId, port), out var target) ? Node(target) : null;

    public static ExecutionPlan Create(ParsedDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var triggers = definition.Nodes.Where(n => NodeCatalog.Find(n.Type)?.Category == "input").ToList();
        if (triggers.Count == 0)
        {
            throw new InvalidOperationException("The workflow definition has no input step; published versions always have one.");
        }

        // Kahn's algorithm; the queue is kept in definition order so the result is stable.
        var index = definition.Nodes.Select((n, i) => (n.Id, i)).ToDictionary(x => x.Id, x => x.i, StringComparer.Ordinal);
        var incoming = definition.Nodes.ToDictionary(n => n.Id, _ => 0, StringComparer.Ordinal);
        var loops = LoopAnalysis.Find(definition);
        var loopEdges = loops.SelectMany(l => l.BackEdgeCandidates).Select(e => e.Id).ToHashSet(StringComparer.Ordinal); // returns to a For each aren't ordering constraints
        var forward = definition.Edges.Where(e => incoming.ContainsKey(e.Target) && incoming.ContainsKey(e.Source) && !loopEdges.Contains(e.Id)).ToList();
        foreach (var edge in forward)
        {
            incoming[edge.Target]++;
        }

        var ready = new SortedSet<int>(definition.Nodes.Where(n => incoming[n.Id] == 0).Select(n => index[n.Id]));
        var ordered = new List<WorkflowNode>();
        while (ready.Count > 0)
        {
            var node = definition.Nodes[ready.Min];
            ready.Remove(ready.Min);
            ordered.Add(node);
            foreach (var edge in forward.Where(e => e.Source == node.Id))
            {
                if (--incoming[edge.Target] == 0)
                {
                    ready.Add(index[edge.Target]);
                }
            }
        }

        if (ordered.Count != definition.Nodes.Count)
        {
            throw new InvalidOperationException("The workflow definition has a cycle; published versions never do.");
        }

        return new ExecutionPlan(definition, triggers, ordered, loops);
    }
}
