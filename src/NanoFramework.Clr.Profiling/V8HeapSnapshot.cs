using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace NanoFramework.Clr.Profiling;

/// <summary>
/// Emits a managed-heap reference graph (from <see cref="ClrInspector.CaptureObjectGraph"/>) as a V8
/// <c>.heapsnapshot</c> — the open format Chrome DevTools' Memory tab loads. DevTools then computes
/// retained sizes, the dominator tree and retainers for free, giving a dotMemory-style heap browser.
/// Node 0 is a synthetic root linked to every object that nothing else references (the graph's roots),
/// so the whole graph is reachable and the dominator tree is meaningful.
/// </summary>
public static class V8HeapSnapshot
{
    private const int NodeFields = 7; // type, name, id, self_size, edge_count, trace_node_id, detachedness

    public static string From(IReadOnlyList<ClrInspector.HeapObject> graph)
    {
        // Node 0 is the synthetic root; objects get node indices 1..N.
        var nodeIndex = new Dictionary<uint, int>();
        for (int i = 0; i < graph.Count; i++)
        {
            nodeIndex[graph[i].Address] = i + 1;
        }

        var referenced = new HashSet<uint>();
        foreach (ClrInspector.HeapObject o in graph)
        {
            foreach (uint r in o.References)
            {
                if (nodeIndex.ContainsKey(r))
                {
                    referenced.Add(r);
                }
            }
        }

        List<int> rootTargets = graph
            .Where(o => !referenced.Contains(o.Address))
            .Select(o => nodeIndex[o.Address])
            .ToList();

        var strings = new List<string>();
        var stringId = new Dictionary<string, int>();
        int Str(string s)
        {
            if (!stringId.TryGetValue(s, out int id))
            {
                id = strings.Count;
                strings.Add(s);
                stringId[s] = id;
            }

            return id;
        }

        Str(string.Empty); // string 0

        var nodes = new List<long>();
        var edges = new List<long>();

        // Node 0: the synthetic root, with an element edge to each top-level object.
        nodes.AddRange(new long[] { 9 /*synthetic*/, Str("(GC roots)"), 1, 0, rootTargets.Count, 0, 0 });
        for (int e = 0; e < rootTargets.Count; e++)
        {
            edges.AddRange(new long[] { 1 /*element*/, e, (long)rootTargets[e] * NodeFields });
        }

        // Object nodes (edge_count counts only references that resolve to a captured object). The node
        // type drives DevTools' rendering: 2=string (label is its value), 1=array, 3=object.
        long nextId = 2;
        foreach (ClrInspector.HeapObject o in graph)
        {
            int resolved = o.References.Count(r => nodeIndex.ContainsKey(r));
            long nodeType = o.DataType switch { 15 => 2, 19 => 1, _ => 3 };
            nodes.AddRange(new long[] { nodeType, Str(o.Label.Length == 0 ? "?" : o.Label), nextId++, o.Bytes, resolved, 0, 0 });
        }

        // Object edges, in node order (so they line up with each node's edge_count).
        foreach (ClrInspector.HeapObject o in graph)
        {
            int e = 0;
            foreach (uint r in o.References)
            {
                if (nodeIndex.TryGetValue(r, out int target))
                {
                    edges.AddRange(new long[] { 1 /*element*/, e++, (long)target * NodeFields });
                }
            }
        }

        var nodesArray = new JsonArray();
        foreach (long n in nodes)
        {
            nodesArray.Add(n);
        }

        var edgesArray = new JsonArray();
        foreach (long e in edges)
        {
            edgesArray.Add(e);
        }

        var stringsArray = new JsonArray();
        foreach (string s in strings)
        {
            stringsArray.Add(s);
        }

        var root = new JsonObject
        {
            ["snapshot"] = new JsonObject
            {
                ["meta"] = new JsonObject
                {
                    ["node_fields"] = new JsonArray("type", "name", "id", "self_size", "edge_count", "trace_node_id", "detachedness"),
                    ["node_types"] = new JsonArray(
                        new JsonArray("hidden", "array", "string", "object", "code", "closure", "regexp", "number", "native", "synthetic", "concatenated string", "sliced string", "symbol", "bigint"),
                        "string", "number", "number", "number", "number", "number"),
                    ["edge_fields"] = new JsonArray("type", "name_or_index", "to_node"),
                    ["edge_types"] = new JsonArray(
                        new JsonArray("context", "element", "property", "internal", "hidden", "shortcut", "weak"),
                        "string_or_number", "node"),
                },
                ["node_count"] = nodes.Count / NodeFields,
                ["edge_count"] = edges.Count / 3,
            },
            ["nodes"] = nodesArray,
            ["edges"] = edgesArray,
            ["strings"] = stringsArray,
        };

        return root.ToJsonString();
    }
}
