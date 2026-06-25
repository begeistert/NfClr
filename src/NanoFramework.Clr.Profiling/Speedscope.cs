using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NanoFramework.Clr.Profiling;

/// <summary>
/// Emits a <see cref="ClrCallProfile"/> as a <see href="https://www.speedscope.app">speedscope</see>
/// file — an open, browser-rendered profile format. With only call counts (no stacks) each method is a
/// single-frame sample weighted by its count, so speedscope shows a flat "what ran most" bar chart;
/// when stack capture lands this can become a real flame graph without changing the consumer.
/// </summary>
public static class Speedscope
{
    public static string FromCallProfile(ClrCallProfile profile, string name = "calls")
    {
        var methods = profile.CallCounts.OrderByDescending(e => e.Value).ToList();

        var frames = new JsonArray();
        var samples = new JsonArray();
        var weights = new JsonArray();
        long total = 0;

        for (int i = 0; i < methods.Count; i++)
        {
            frames.Add(new JsonObject { ["name"] = methods[i].Key });
            samples.Add(new JsonArray { i });
            weights.Add(methods[i].Value);
            total += methods[i].Value;
        }

        var root = new JsonObject
        {
            ["$schema"] = "https://www.speedscope.app/file-format-schema.json",
            ["name"] = name,
            ["shared"] = new JsonObject { ["frames"] = frames },
            ["profiles"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "sampled",
                    ["name"] = name,
                    ["unit"] = "none",
                    ["startValue"] = 0,
                    ["endValue"] = total,
                    ["samples"] = samples,
                    ["weights"] = weights,
                },
            },
        };

        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }
}
