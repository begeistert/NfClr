using System.Collections.Generic;
using NanoFramework.Clr;
using Xunit;

namespace NanoFramework.Clr.Core.Tests;

public class ClrLayoutTests
{
    [Fact]
    public void FromManifest_overrides_supplied_fields_and_defaults_the_rest()
    {
        // A manifest that carries two derived offsets; everything else is absent.
        var supplied = new Dictionary<string, uint> { ["ASM_Header"] = 0x99, ["EE_CurrentThread"] = 0x111 };
        ClrLayout layout = ClrLayout.FromManifest(f => supplied.TryGetValue(f, out uint v) ? v : null);

        Assert.Equal(0x99u, layout.ASM_Header);            // taken from the manifest
        Assert.Equal(0x111u, layout.EE_CurrentThread);     // taken from the manifest
        Assert.Equal(ClrLayout.Default.MD_Name, layout.MD_Name);                 // absent → default
        Assert.Equal(ClrLayout.Default.DATATYPE_FreeBlock, layout.DATATYPE_FreeBlock); // constant → always default
    }

    [Fact]
    public void FromManifest_with_no_entries_equals_default()
    {
        Assert.Equal(ClrLayout.Default, ClrLayout.FromManifest(_ => null));
    }
}
