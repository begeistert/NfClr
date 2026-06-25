using NanoFramework.Clr;
using Xunit;

namespace NanoFramework.Clr.Core.Tests;

// Exercises the heap walk against a hand-built synthetic RAM image — no emulator, no chip. Proves the
// core logic in isolation and that the RAM window now comes from IClrMemory (not a baked-in constant).
public class CaptureHeapTests
{
    // A byte-addressable RAM image implementing IClrMemory, with little-endian writers for the test.
    private sealed class FakeMemory : IClrMemory
    {
        private readonly byte[] _ram;
        public FakeMemory(uint start, int size) { RamStart = start; _ram = new byte[size]; }

        public uint RamStart { get; }
        public uint RamEnd => RamStart + (uint)_ram.Length;

        public byte ReadByte(uint a) => a >= RamStart && a < RamEnd ? _ram[a - RamStart] : (byte)0;
        public ushort ReadHalfWord(uint a) => (ushort)(ReadByte(a) | (ReadByte(a + 1) << 8));
        public uint ReadWord(uint a) => (uint)(ReadByte(a) | (ReadByte(a + 1) << 8) | (ReadByte(a + 2) << 16) | (ReadByte(a + 3) << 24));

        public void Word(uint a, uint v) { for (int i = 0; i < 4; i++) _ram[a - RamStart + i] = (byte)(v >> (8 * i)); }
        public void Half(uint a, ushort v) { _ram[a - RamStart] = (byte)v; _ram[a - RamStart + 1] = (byte)(v >> 8); }
        public void Byte(uint a, byte v) => _ram[a - RamStart] = v;
    }

    // Builds one cluster of three blocks: a 24-byte Class, a 36-byte Array, and a 48-byte free block.
    private static (FakeMemory Mem, uint Ee) BuildHeap()
    {
        const uint Ee = 0x20001000, Cluster = 0x20002000, Payload = 0x20002100;
        var mem = new FakeMemory(0x20000000, 0x10000);

        mem.Word(Ee + 256, Cluster); // CLR_RT_ExecutionEngine.m_heap.m_first
        mem.Word(Cluster + 4, 0);     // node 'next' -> 0 stops the cluster walk
        mem.Word(Cluster + 24, Payload); // m_payloadStart

        uint p = Payload;
        void Block(byte dataType, ushort sizeInBlocks)
        {
            mem.Byte(p, dataType);
            mem.Half(p + 2, sizeInBlocks); // size in 12-byte heap blocks
            p += (uint)(sizeInBlocks * 12);
        }

        Block(17, 2); // DATATYPE_CLASS, 24 B
        Block(19, 3); // DATATYPE_SZARRAY, 36 B
        Block(24, 4); // DATATYPE_FREEBLOCK, 48 B
        mem.Word(Cluster + 28, p); // m_payloadEnd

        return (mem, Ee);
    }

    [Fact]
    public void Walks_the_payload_and_tallies_used_free_and_kinds()
    {
        var (mem, ee) = BuildHeap();

        ClrInspector.HeapSnapshot snap = new ClrInspector(mem, typeSystemAddress: 0).CaptureHeap(ee);

        Assert.Equal(108, snap.TotalBytes); // 24 + 36 + 48
        Assert.Equal(60, snap.UsedBytes);   // 24 + 36
        Assert.Equal(48, snap.FreeBytes);
        Assert.Equal(3, snap.BlockCount);
        Assert.Equal(1, snap.FreeBlockCount);
        Assert.Equal(24, snap.ByKind["Class"].Bytes);
        Assert.Equal(36, snap.ByKind["Array"].Bytes);
        Assert.False(snap.ByKind.ContainsKey("Free")); // free space is not an object kind
    }

    [Fact]
    public void A_cluster_pointer_outside_RAM_yields_an_empty_snapshot()
    {
        var mem = new FakeMemory(0x20000000, 0x1000);
        mem.Word(0x20000000 + 256, 0xFFFFFFFF); // m_heap.m_first points outside RAM

        ClrInspector.HeapSnapshot snap = new ClrInspector(mem, typeSystemAddress: 0).CaptureHeap(0x20000000);

        Assert.Equal(0, snap.TotalBytes);
        Assert.Empty(snap.ByKind);
    }
}
