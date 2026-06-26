using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NanoFramework.Clr.Profiling;

/// <summary>
/// A profiling result — any of a managed-heap snapshot, a heap allocation delta, and a method call
/// profile — bundled with a title and rendered to several formats. The capture itself comes from the
/// chip-agnostic core (<see cref="ClrSession"/>/<see cref="ClrInspector"/>); this is the presentation.
/// </summary>
public sealed class ProfileReport
{
    public ProfileReport(string title) => Title = title;

    public string Title { get; }

    /// <summary>A heap snapshot (used/free + per-kind breakdown), if captured.</summary>
    public ClrInspector.HeapSnapshot? Heap { get; init; }

    /// <summary>What an operation allocated (a snapshot diff), if measured.</summary>
    public ClrInspector.HeapSnapshotDelta? Allocated { get; init; }

    /// <summary>Instructions executed for the measured operation, if counted.</summary>
    public long? Instructions { get; init; }

    /// <summary>A method call profile, if captured.</summary>
    public ClrCallProfile? Calls { get; init; }

    /// <summary>GC counters (collections run, heap size/free), if read.</summary>
    public ClrInspector.GcStats? Gc { get; init; }

    /// <summary>How many of the top entries the Markdown breakdowns show (the rest are summed as "other").</summary>
    public int Top { get; set; } = 12;

    /// <summary>Renders the report as Markdown — for CI logs and PR comments.</summary>
    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        sb.Append("# ").AppendLine(Title);

        if (Heap is { } heap)
        {
            sb.AppendLine().AppendLine("## Managed heap").AppendLine()
              .AppendLine("| | bytes |")
              .AppendLine("|---|--:|")
              .Append("| used | ").Append(heap.UsedBytes).AppendLine(" |")
              .Append("| free | ").Append(heap.FreeBytes).AppendLine(" |")
              .Append("| total | ").Append(heap.TotalBytes).AppendLine(" |")
              .Append("| blocks | ").Append(heap.BlockCount).AppendLine(" |")
              .AppendLine().AppendLine("| kind | objects | bytes |").AppendLine("|---|--:|--:|");
            foreach (var (kind, count, bytes) in TopKinds(heap.ByKind))
            {
                sb.Append("| ").Append(kind).Append(" | ").Append(count).Append(" | ").Append(bytes).AppendLine(" |");
            }
        }

        if (Gc is { } gc)
        {
            sb.AppendLine().AppendLine("## GC").AppendLine()
              .Append("**").Append(gc.Collections).Append(" collections**");
            if (gc.TotalBytes > 0)
            {
                sb.Append(" · ").Append(gc.FreeBytes).Append('/').Append(gc.TotalBytes).Append(" bytes free at last GC");
            }

            sb.AppendLine();
        }

        if (Allocated is { } delta)
        {
            sb.AppendLine().Append("## Allocated");
            if (Instructions is { } instr)
            {
                sb.Append(" (").Append(instr).Append(" instructions)");
            }

            sb.AppendLine().AppendLine()
              .Append("**+").Append(delta.UsedBytes).Append(" bytes** in ").Append(Signed(delta.BlockCount)).AppendLine(" blocks")
              .AppendLine().AppendLine("| kind | Δ objects | Δ bytes |").AppendLine("|---|--:|--:|");
            foreach (var (kind, count, bytes) in TopKinds(delta.ByKind))
            {
                sb.Append("| ").Append(kind).Append(" | ").Append(Signed(count)).Append(" | ").Append(Signed(bytes)).AppendLine(" |");
            }
        }

        if (Calls is { } calls)
        {
            sb.AppendLine().Append("## Calls (").Append(calls.Instructions).Append(" instructions, ")
              .Append(calls.Cycles).AppendLine(" cycles)").AppendLine()
              .AppendLine("| method | calls |").AppendLine("|---|--:|");
            foreach (var entry in calls.CallCounts.OrderByDescending(e => e.Value).Take(Top))
            {
                sb.Append("| ").Append(entry.Key).Append(" | ").Append(entry.Value).AppendLine(" |");
            }
        }

        return sb.ToString();
    }

    /// <summary>Renders the report as JSON — the machine-readable source of truth (e.g. for CI diffing).</summary>
    public string ToJson()
    {
        var root = new JsonObject { ["title"] = Title };

        if (Heap is { } heap)
        {
            root["heap"] = new JsonObject
            {
                ["totalBytes"] = heap.TotalBytes,
                ["usedBytes"] = heap.UsedBytes,
                ["freeBytes"] = heap.FreeBytes,
                ["blockCount"] = heap.BlockCount,
                ["freeBlockCount"] = heap.FreeBlockCount,
                ["byKind"] = KindObject(heap.ByKind),
            };
        }

        if (Allocated is { } delta)
        {
            root["allocated"] = new JsonObject
            {
                ["usedBytes"] = delta.UsedBytes,
                ["blockCount"] = delta.BlockCount,
                ["byKind"] = KindObject(delta.ByKind),
            };
        }

        if (Instructions is { } instr)
        {
            root["instructions"] = instr;
        }

        if (Calls is { } calls)
        {
            var counts = new JsonObject();
            foreach (var entry in calls.CallCounts.OrderByDescending(e => e.Value))
            {
                counts[entry.Key] = entry.Value;
            }

            root["calls"] = new JsonObject
            {
                ["instructions"] = calls.Instructions,
                ["cycles"] = calls.Cycles,
                ["counts"] = counts,
            };
        }

        if (Gc is { } gc)
        {
            root["gc"] = new JsonObject
            {
                ["collections"] = gc.Collections,
                ["totalBytes"] = gc.TotalBytes,
                ["freeBytes"] = gc.FreeBytes,
            };
        }

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static JsonObject KindObject(IReadOnlyDictionary<string, ClrInspector.HeapKind> byKind)
    {
        var obj = new JsonObject();
        foreach (var (kind, count, bytes) in byKind.Select(e => (e.Key, e.Value.Count, e.Value.Bytes)).OrderByDescending(e => e.Bytes))
        {
            obj[kind] = new JsonObject { ["count"] = count, ["bytes"] = bytes };
        }

        return obj;
    }

    // The top-N kinds by absolute byte size, with the remainder folded into one "other" row.
    private IEnumerable<(string Kind, long Count, long Bytes)> TopKinds(IReadOnlyDictionary<string, ClrInspector.HeapKind> byKind)
    {
        var ordered = byKind
            .Select(e => (Kind: e.Key, Count: (long)e.Value.Count, Bytes: e.Value.Bytes))
            .OrderByDescending(e => e.Bytes < 0 ? -e.Bytes : e.Bytes)
            .ToList();

        foreach (var row in ordered.Take(Top))
        {
            yield return row;
        }

        var rest = ordered.Skip(Top).ToList();
        if (rest.Count > 0)
        {
            yield return ("other", rest.Sum(r => r.Count), rest.Sum(r => r.Bytes));
        }
    }

    private static string Signed(long v) => v >= 0 ? "+" + v : v.ToString();
}
