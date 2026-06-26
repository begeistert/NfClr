using System;
using System.Text.Json;
using NanoFramework.Clr;
using NanoFramework.Clr.Profiling;
using Xunit;

namespace NanoFramework.Clr.Profiling.Tests;

// Validates the V8 .heapsnapshot emitter against a fabricated reference graph — no emulator. A valid
// snapshot is one Chrome DevTools can load: node_count/edge_count consistent with the flat arrays, the
// per-node edge counts summing to edge_count, and every to_node a real node offset.
public class V8HeapSnapshotTests
{
    [Fact]
    public void Emits_a_structurally_valid_snapshot()
    {
        // Foo -> Bar; Bar -> nothing. So Foo is a root (nothing references it), Bar is referenced.
        var graph = new[]
        {
            new ClrInspector.HeapObject(0x100, "Foo", 24, new uint[] { 0x200 }, DataType: 17),
            new ClrInspector.HeapObject(0x200, "Bar", 12, Array.Empty<uint>(), DataType: 17),
        };

        using var doc = JsonDocument.Parse(V8HeapSnapshot.From(graph));
        JsonElement snapshot = doc.RootElement.GetProperty("snapshot");
        int nodeFields = snapshot.GetProperty("meta").GetProperty("node_fields").GetArrayLength();
        int edgeFields = snapshot.GetProperty("meta").GetProperty("edge_fields").GetArrayLength();
        int nodeCount = snapshot.GetProperty("node_count").GetInt32();
        int edgeCount = snapshot.GetProperty("edge_count").GetInt32();
        JsonElement nodes = doc.RootElement.GetProperty("nodes");
        JsonElement edges = doc.RootElement.GetProperty("edges");

        // Synthetic root + Foo + Bar = 3 nodes; root->Foo + Foo->Bar = 2 edges.
        Assert.Equal(3, nodeCount);
        Assert.Equal(2, edgeCount);
        Assert.Equal(nodeCount * nodeFields, nodes.GetArrayLength());
        Assert.Equal(edgeCount * edgeFields, edges.GetArrayLength());

        // Per-node edge_count (field index 4) sums to edge_count.
        int sum = 0;
        for (int i = 0; i < nodeCount; i++)
        {
            sum += nodes[(i * nodeFields) + 4].GetInt32();
        }

        Assert.Equal(edgeCount, sum);

        // Every to_node (edge field index 2) is a valid node offset.
        for (int j = 0; j < edgeCount; j++)
        {
            int toNode = edges[(j * edgeFields) + 2].GetInt32();
            Assert.True(toNode >= 0 && toNode < nodes.GetArrayLength() && toNode % nodeFields == 0);
        }
    }
}
