using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NanoFramework.Clr.Profiling;

/// <summary>
/// Emits a <see cref="ClrCallProfile"/> as a <see href="https://www.speedscope.app">speedscope</see>
/// file — an open, browser-rendered profile format. When the profile carries call stacks, each sample
/// is the full stack (root → leaf) weighted by how often it was hit: a real flame graph. With only
/// counts it degrades to a flat "what ran most" chart — same format, same viewer.
/// </summary>
public static class Speedscope
{
    public static string FromCallProfile(ClrCallProfile profile, string name = "calls")
    {
        var frameIds = new Dictionary<string, int>();
        int FrameId(string method)
        {
            if (!frameIds.TryGetValue(method, out int id))
            {
                id = frameIds.Count;
                frameIds[method] = id;
            }

            return id;
        }

        var samples = new JsonArray();
        var weights = new JsonArray();
        long total = 0;

        if (profile.Stacks.Count > 0)
        {
            foreach (ClrStackSample stack in profile.Stacks.OrderByDescending(s => s.Count))
            {
                var frameRefs = new JsonArray();
                foreach (string method in stack.Frames)
                {
                    frameRefs.Add(FrameId(method));
                }

                samples.Add(frameRefs);
                weights.Add(stack.Count);
                total += stack.Count;
            }
        }
        else
        {
            foreach (KeyValuePair<string, int> entry in profile.CallCounts.OrderByDescending(e => e.Value))
            {
                samples.Add(new JsonArray { FrameId(entry.Key) });
                weights.Add(entry.Value);
                total += entry.Value;
            }
        }

        var frames = new JsonArray();
        foreach (string method in frameIds.OrderBy(e => e.Value).Select(e => e.Key))
        {
            frames.Add(new JsonObject { ["name"] = method });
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
