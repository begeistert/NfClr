using System.Linq;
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

    [Fact]
    public void CaptureObjectGraph_reads_field_array_and_string_references()
    {
        var mem = new FakeMemory(0x20000000, 0x10000);
        const uint Ee = 0x20001000, Cluster = 0x20002000, Payload = 0x20002100;
        uint a = Payload, b = a + 24, c = b + 36, d = c + 12, e = d + 12;

        mem.Word(Ee + 256, Cluster);
        mem.Word(Cluster + 4, 0);
        mem.Word(Cluster + 24, Payload);
        mem.Word(Cluster + 28, e + 24); // payload end (E is 2 blocks = 24 B)

        // A: a Class (2 blocks); its one field is an OBJECT reference to B.
        mem.Byte(a, 17);
        mem.Half(a + 2, 2);
        mem.Byte(a + 12, 16);  // field block dataType = OBJECT
        mem.Word(a + 16, b);   // field value = &B

        // B: a reference SZARRAY (3 blocks) of two elements -> C, D.
        mem.Byte(b, 19);
        mem.Half(b + 2, 3);
        mem.Word(b + 12, 2);   // m_numOfElements
        mem.Byte(b + 17, 4);   // m_sizeOfElement
        mem.Byte(b + 18, 1);   // m_fReference
        mem.Word(b + 20, c);
        mem.Word(b + 24, d);

        // C, D: plain Classes (1 block each).
        mem.Byte(c, 17);
        mem.Half(c + 2, 1);
        mem.Byte(d, 17);
        mem.Half(d + 2, 1);

        // E: a String (2 blocks) whose value pointer -> "Hi".
        mem.Byte(e, 15);
        mem.Half(e + 2, 2);
        mem.Word(e + 4, 0x20003000);
        mem.Byte(0x20003000, (byte)'H');
        mem.Byte(0x20003001, (byte)'i');
        mem.Byte(0x20003002, 0);

        var byAddr = new ClrInspector(mem, typeSystemAddress: 0)
            .CaptureObjectGraph(Ee)
            .ToDictionary(o => o.Address);

        Assert.Equal(5, byAddr.Count);
        Assert.Equal(new[] { b }, byAddr[a].References);        // field reference
        Assert.Equal(new[] { c, d }, byAddr[b].References);     // array element references
        Assert.Empty(byAddr[c].References);
        Assert.Equal("\"Hi\"", byAddr[e].Label);               // string value as label
    }
}
