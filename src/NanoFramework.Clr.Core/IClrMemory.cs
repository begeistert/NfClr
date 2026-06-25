namespace NanoFramework.Clr;

/// <summary>
/// Random-access read of the target's address space — the one chip-specific thing the CLR walker
/// needs. An emulator adapter implements it over its bus; a core dump could implement it over a file.
/// Addresses are absolute (the layout/symbol addresses the <see cref="ClrInspector"/> resolves).
/// </summary>
public interface IClrMemory
{
    /// <summary>Reads the 32-bit little-endian word at <paramref name="address"/>.</summary>
    uint ReadWord(uint address);

    /// <summary>Reads the 16-bit little-endian half-word at <paramref name="address"/>.</summary>
    ushort ReadHalfWord(uint address);

    /// <summary>Reads the byte at <paramref name="address"/>.</summary>
    byte ReadByte(uint address);

    /// <summary>
    /// Start of the target's RAM window. Used to bound-check pointers while walking the heap, so a
    /// stale/garbage link can never read outside RAM — and so the walk is not tied to any one chip's map.
    /// </summary>
    uint RamStart { get; }

    /// <summary>End (exclusive) of the target's RAM window.</summary>
    uint RamEnd { get; }
}
