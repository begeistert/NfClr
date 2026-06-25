using System.Collections.Generic;
using System.Text.Json;
using NanoFramework.Clr;
using NanoFramework.Clr.Profiling;
using Xunit;

namespace NanoFramework.Clr.Profiling.Tests;

// These tests build reports from fabricated snapshots/profiles — no emulator, no chip — which is the
// point: the profiling layer depends only on the chip-agnostic core data models.
public class ProfileReportTests
{
    private static ClrInspector.HeapSnapshot Snapshot() => new(
        TotalBytes: 1000,
        UsedBytes: 600,
        FreeBytes: 400,
        BlockCount: 10,
        FreeBlockCount: 1,
        ByKind: new Dictionary<string, ClrInspector.HeapKind>
        {
            ["Class"] = new(5, 300),
            ["Array"] = new(3, 200),
            ["String"] = new(2, 100),
        });

    [Fact]
    public void Markdown_carries_heap_totals_and_kinds()
    {
        string md = new ProfileReport("Heap") { Heap = Snapshot() }.ToMarkdown();

        Assert.Contains("# Heap", md);
        Assert.Contains("| used | 600 |", md);
        Assert.Contains("| total | 1000 |", md);
        Assert.Contains("Class", md);
    }

    [Fact]
    public void Json_is_valid_and_carries_the_numbers()
    {
        string json = new ProfileReport("Heap") { Heap = Snapshot() }.ToJson();

        using var doc = JsonDocument.Parse(json);
        JsonElement heap = doc.RootElement.GetProperty("heap");
        Assert.Equal(600, heap.GetProperty("usedBytes").GetInt64());
        Assert.Equal(1000, heap.GetProperty("totalBytes").GetInt64());
        Assert.Equal(300, heap.GetProperty("byKind").GetProperty("Class").GetProperty("bytes").GetInt64());
    }

    [Fact]
    public void Allocation_delta_renders_signed_with_instructions()
    {
        var delta = new ClrInspector.HeapSnapshotDelta(
            UsedBytes: 1740,
            BlockCount: 42,
            ByKind: new Dictionary<string, ClrInspector.HeapKind> { ["Class"] = new(24, 2304) });

        string md = new ProfileReport("Alloc") { Allocated = delta, Instructions = 815750 }.ToMarkdown();

        Assert.Contains("+1740 bytes", md);
        Assert.Contains("815750 instructions", md);
        Assert.Contains("+24", md);
    }

    [Fact]
    public void Speedscope_is_valid_and_weights_sum_to_total()
    {
        var profile = new ClrCallProfile(
            Instructions: 1000,
            Cycles: 2000,
            CallCounts: new Dictionary<string, int> { ["A!m"] = 7, ["B!n"] = 3 });

        using var doc = JsonDocument.Parse(Speedscope.FromCallProfile(profile));
        JsonElement prof = doc.RootElement.GetProperty("profiles")[0];

        Assert.Equal("sampled", prof.GetProperty("type").GetString());
        Assert.Equal(10, prof.GetProperty("endValue").GetInt64()); // 7 + 3
        Assert.Equal(2, doc.RootElement.GetProperty("shared").GetProperty("frames").GetArrayLength());
    }
}
