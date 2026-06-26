using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace NanoFramework.Clr;

// Symbol addresses + struct layout + native-assembly checksums, all read straight from a nanoCLR ELF —
// so nothing about the firmware is hardcoded or hand-written.
public sealed record FirmwareDescriptor(
    IReadOnlyDictionary<string, uint> Symbols,
    IReadOnlyDictionary<string, uint> Layout,
    IReadOnlyDictionary<string, uint> NativeChecksums);

public static class FirmwareElf
{
    // ClrLayout field -> DWARF path(s); multiple paths are nested members whose offsets sum (m_call.m_assm).
    private static readonly (string Field, string[] Path)[] LayoutFields =
    {
        ("TS_Assemblies", new[] { "CLR_RT_TypeSystem.m_assemblies" }),
        ("TS_AssembliesMax", new[] { "CLR_RT_TypeSystem.m_assembliesMax" }),
        ("ASM_Header", new[] { "CLR_RT_Assembly.m_header" }),
        ("ASM_Name", new[] { "CLR_RT_Assembly.m_szName" }),
        ("ASM_StaticFields", new[] { "CLR_RT_Assembly.m_pStaticFields" }),
        ("ASM_XrefFieldDef", new[] { "CLR_RT_Assembly.m_pCrossReference_FieldDef" }),
        ("ASM_TablesSize", new[] { "CLR_RT_Assembly.m_pTablesSize" }),
        ("HB_Size", new[] { "CLR_RT_HeapBlock" }),
        ("HB_Data", new[] { "CLR_RT_HeapBlock.m_data" }),
        ("EE_Heap", new[] { "CLR_RT_ExecutionEngine.m_heap" }),
        ("EE_CurrentThread", new[] { "CLR_RT_ExecutionEngine.m_currentThread" }),
        ("EE_ThreadsReady", new[] { "CLR_RT_ExecutionEngine.m_threadsReady" }),
        ("EE_ThreadsWaiting", new[] { "CLR_RT_ExecutionEngine.m_threadsWaiting" }),
        ("TH_StackFrames", new[] { "CLR_RT_Thread.m_stackFrames" }),
        ("SF_CallAssm", new[] { "CLR_RT_StackFrame.m_call", "CLR_RT_MethodDef_Instance.m_assm" }),
        ("SF_CallTarget", new[] { "CLR_RT_StackFrame.m_call", "CLR_RT_MethodDef_Instance.m_target" }),
        ("ARR_NumElems", new[] { "CLR_RT_HeapBlock_Array.m_numOfElements" }),
        ("ARR_SizeElem", new[] { "CLR_RT_HeapBlock_Array.m_sizeOfElement" }),
        ("CLUSTER_PayloadStart", new[] { "CLR_RT_HeapCluster.m_payloadStart" }),
        ("CLUSTER_PayloadEnd", new[] { "CLR_RT_HeapCluster.m_payloadEnd" }),
        ("TD_Name", new[] { "CLR_RECORD_TYPEDEF.name" }),
        ("FD_Name", new[] { "CLR_RECORD_FIELDDEF.name" }),
        ("MD_Name", new[] { "CLR_RECORD_METHODDEF.name" }),
        ("SOT", new[] { "CLR_RECORD_ASSEMBLY.startOfTables" }),
    };

    // Generic nanoCLR runtime symbols, by clean (demangled) name. Chip-specific ones (the PIO native call)
    // are passed in by the caller.
    public static readonly (string Name, string Match)[] CoreSymbols =
    {
        ("g_CLR_RT_TypeSystem", "g_CLR_RT_TypeSystem"),
        ("g_CLR_RT_ExecutionEngine", "g_CLR_RT_ExecutionEngine"),
        ("g_CLR_RT_GarbageCollector", "g_CLR_RT_GarbageCollector"),
        ("Execute_IL", "CLR_RT_Thread.Execute_IL"),
        ("c_CLR_StringTable_Data", "c_CLR_StringTable_Data"),
        ("c_CLR_StringTable_Lookup", "c_CLR_StringTable_Lookup"),
    };

    public static FirmwareDescriptor Read(byte[] elf, params (string Name, string Match)[] extra)
    {
        var image = new ElfImage(elf);
        List<ElfImage.Symbol> symbols = image.Symbols().ToList();
        var clean = symbols.Select(s => (Name: Demangle(s.Name), s.Value)).ToList();

        // Resolve by clean qualified name: exact, else a qualified substring (covers the signature-mangled
        // native-method stubs the metadata processor emits).
        var resolved = new Dictionary<string, uint>();
        foreach ((string name, string match) in CoreSymbols.Concat(extra))
        {
            int i = clean.FindIndex(c => c.Name == match);
            if (i < 0)
            {
                i = clean.FindIndex(c => c.Name.Contains(match));
            }

            if (i >= 0)
            {
                resolved[name] = clean[i].Value;
            }
        }

        // c_CLR_StringTable_Size has no symbol; it equals the lookup table's u16 element count.
        foreach (ElfImage.Symbol s in symbols)
        {
            if (s.Size > 0 && Demangle(s.Name) == "c_CLR_StringTable_Lookup")
            {
                resolved["c_CLR_StringTable_Size"] = s.Size / 2;
                break;
            }
        }

        Dictionary<string, int> dwarf = DwarfStructs.ReadLayouts(image);
        var layout = new Dictionary<string, uint>();
        foreach ((string field, string[] path) in LayoutFields)
        {
            int sum = 0;
            bool ok = true;
            foreach (string part in path)
            {
                if (dwarf.TryGetValue(part, out int v))
                {
                    sum += v;
                }
                else
                {
                    ok = false;
                    break;
                }
            }

            if (ok)
            {
                layout[field] = (uint)sum;
            }
        }

        // CLR_RT_NativeAssemblyData per native assembly: name + checksum, offsets from DWARF like the rest.
        int nameOff = dwarf.GetValueOrDefault("CLR_RT_NativeAssemblyData.m_szAssemblyName", 0);
        int sumOff = dwarf.GetValueOrDefault("CLR_RT_NativeAssemblyData.m_checkSum", 4);
        var checksums = new Dictionary<string, uint>();
        foreach (ElfImage.Symbol s in symbols)
        {
            if (!s.Name.Contains("g_CLR_AssemblyNative_"))
            {
                continue;
            }

            string asmName = image.ReadCStrAt(image.ReadU32At(s.Value + (uint)nameOff));
            if (asmName.Length > 0)
            {
                checksums[asmName] = image.ReadU32At(s.Value + (uint)sumOff);
            }
        }

        return new FirmwareDescriptor(resolved, layout, checksums);
    }

    // Minimal Itanium demangle to a qualified name: _ZN<len><part>..E -> "part.part"; _Z[L]<len><name> -> name.
    private static string Demangle(string s)
    {
        if (s.StartsWith("_ZN"))
        {
            int i = 3;
            var parts = new List<string>();
            while (i < s.Length && char.IsDigit(s[i]))
            {
                int len = 0;
                while (i < s.Length && char.IsDigit(s[i]))
                {
                    len = (len * 10) + (s[i] - '0');
                    i++;
                }

                if (i + len > s.Length)
                {
                    break;
                }

                parts.Add(s.Substring(i, len));
                i += len;
            }

            return string.Join(".", parts);
        }

        if (s.StartsWith("_Z"))
        {
            int i = s.StartsWith("_ZL") ? 3 : 2;
            int len = 0;
            while (i < s.Length && char.IsDigit(s[i]))
            {
                len = (len * 10) + (s[i] - '0');
                i++;
            }

            return len > 0 && i + len <= s.Length ? s.Substring(i, len) : s;
        }

        return s;
    }
}

// Minimal ELF32 little-endian reader: sections, .symtab, and vaddr-addressed reads.
public sealed class ElfImage
{
    private readonly byte[] _data;
    private readonly Dictionary<string, (uint Offset, uint Size, uint Addr)> _sections = new();

    public ElfImage(byte[] data)
    {
        _data = data;
        if (data.Length < 0x34 || data[0] != 0x7F || data[1] != (byte)'E' || data[2] != (byte)'L' || data[3] != (byte)'F')
        {
            throw new InvalidDataException("not an ELF file");
        }

        if (data[4] != 1 || data[5] != 1)
        {
            throw new InvalidDataException("expected a little-endian ELF32 image");
        }

        uint shoff = U32(0x20);
        ushort shentsize = U16(0x2E);
        ushort shnum = U16(0x30);
        ushort shstrndx = U16(0x32);

        uint shstrOff = U32((int)(shoff + (uint)shstrndx * shentsize) + 0x10);
        for (int i = 0; i < shnum; i++)
        {
            int sh = (int)shoff + (i * shentsize);
            string name = ReadCStr((int)(shstrOff + U32(sh)));
            _sections[name] = (U32(sh + 0x10), U32(sh + 0x14), U32(sh + 0x0C));
        }
    }

    public byte[] Raw => _data;

    public uint U32(int o) => BitConverter.ToUInt32(_data, o);

    public ushort U16(int o) => BitConverter.ToUInt16(_data, o);

    public string ReadCStr(int offset)
    {
        int end = offset;
        while (end < _data.Length && _data[end] != 0)
        {
            end++;
        }

        return Encoding.ASCII.GetString(_data, offset, end - offset);
    }

    public (uint Offset, uint Size)? Section(string name) =>
        _sections.TryGetValue(name, out (uint Offset, uint Size, uint Addr) s) ? (s.Offset, s.Size) : null;

    // Maps a virtual address to a file offset via the allocated section that covers it (-1 if none).
    private int FileOffset(uint vaddr)
    {
        foreach ((uint Offset, uint Size, uint Addr) s in _sections.Values)
        {
            if (s.Addr != 0 && vaddr >= s.Addr && vaddr < s.Addr + s.Size)
            {
                return (int)(s.Offset + (vaddr - s.Addr));
            }
        }

        return -1;
    }

    public byte[] DataAt(uint vaddr, int len)
    {
        int o = FileOffset(vaddr);
        return o < 0 || o + len > _data.Length ? Array.Empty<byte>() : _data[o..(o + len)];
    }

    public uint ReadU32At(uint vaddr)
    {
        int o = FileOffset(vaddr);
        return o < 0 || o + 4 > _data.Length ? 0u : BitConverter.ToUInt32(_data, o);
    }

    public string ReadCStrAt(uint vaddr)
    {
        int o = FileOffset(vaddr);
        return o < 0 ? string.Empty : ReadCStr(o);
    }

    public readonly record struct Symbol(string Name, uint Value, uint Size);

    public IEnumerable<Symbol> Symbols()
    {
        if (Section(".symtab") is not { } symtab || Section(".strtab") is not { } strtab)
        {
            yield break;
        }

        for (uint o = 0; o + 16 <= symtab.Size; o += 16)
        {
            int s = (int)(symtab.Offset + o);
            uint nameIdx = U32(s);
            if (nameIdx == 0)
            {
                continue;
            }

            string name = ReadCStr((int)(strtab.Offset + nameIdx));
            if (name.Length > 0)
            {
                yield return new Symbol(name, U32(s + 4), U32(s + 8));
            }
        }
    }
}

// Struct field offsets from DWARF 4/5: "Struct.member" -> offset, "Struct" -> byte size.
public static class DwarfStructs
{
    private const int TagStructureType = 0x13, TagUnionType = 0x17, TagMember = 0x0d;
    private const int AtName = 0x03, AtByteSize = 0x0b, AtDataMemberLocation = 0x38;
    private const int FormImplicitConst = 0x21, FormIndirect = 0x16;

    private readonly record struct Abbrev(int Tag, bool HasChildren, List<(int Attr, int Form, long Implicit)> Attrs);

    public static Dictionary<string, int> ReadLayouts(ElfImage elf)
    {
        var result = new Dictionary<string, int>();
        if (elf.Section(".debug_info") is not { } info || elf.Section(".debug_abbrev") is not { } abbrevSec)
        {
            return result;
        }

        (uint Offset, uint Size)? strSec = elf.Section(".debug_str");
        (uint Offset, uint Size)? lineStrSec = elf.Section(".debug_line_str");
        byte[] d = elf.Raw;

        int p = (int)info.Offset;
        int infoEnd = (int)(info.Offset + info.Size);
        while (p + 4 <= infoEnd)
        {
            uint unitLength = BitConverter.ToUInt32(d, p);
            p += 4;
            int cuEnd = p + (int)unitLength;
            ushort version = BitConverter.ToUInt16(d, p);
            p += 2;

            uint abbrevOffset;
            byte addressSize;
            if (version >= 5)
            {
                p += 1;
                addressSize = d[p];
                p += 1;
                abbrevOffset = BitConverter.ToUInt32(d, p);
                p += 4;
            }
            else
            {
                abbrevOffset = BitConverter.ToUInt32(d, p);
                p += 4;
                addressSize = d[p];
                p += 1;
            }

            Dictionary<ulong, Abbrev> abbrevs = ParseAbbrev(d, (int)(abbrevSec.Offset + abbrevOffset));

            var enclosing = new List<string?> { null };
            int depth = 0;
            while (p < cuEnd)
            {
                ulong code = ReadULeb(d, ref p);
                if (code == 0)
                {
                    if (depth > 0)
                    {
                        enclosing.RemoveAt(enclosing.Count - 1);
                        depth--;
                    }

                    continue;
                }

                if (!abbrevs.TryGetValue(code, out Abbrev abbrev))
                {
                    break;
                }

                string? name = null;
                long memberLoc = long.MinValue;
                long byteSize = long.MinValue;
                foreach ((int attr, int form, long implicitVal) in abbrev.Attrs)
                {
                    (long val, string? str) = ReadForm(d, ref p, form, addressSize, implicitVal, strSec, lineStrSec);
                    switch (attr)
                    {
                        case AtName: name = str; break;
                        case AtDataMemberLocation: memberLoc = val; break;
                        case AtByteSize: byteSize = val; break;
                    }
                }

                bool isStruct = abbrev.Tag is TagStructureType or TagUnionType;
                if (abbrev.Tag == TagMember && memberLoc != long.MinValue && name != null && enclosing[depth] != null)
                {
                    result[$"{enclosing[depth]}.{name}"] = (int)memberLoc;
                }
                else if (isStruct && name != null && byteSize != long.MinValue)
                {
                    result[name] = (int)byteSize;
                }

                if (abbrev.HasChildren)
                {
                    enclosing.Add(isStruct ? name : null);
                    depth++;
                }
            }

            p = cuEnd;
        }

        return result;
    }

    private static Dictionary<ulong, Abbrev> ParseAbbrev(byte[] d, int start)
    {
        var table = new Dictionary<ulong, Abbrev>();
        int p = start;
        while (true)
        {
            ulong code = ReadULeb(d, ref p);
            if (code == 0)
            {
                break;
            }

            int tag = (int)ReadULeb(d, ref p);
            bool hasChildren = d[p++] != 0;
            var attrs = new List<(int, int, long)>();
            while (true)
            {
                int attr = (int)ReadULeb(d, ref p);
                int form = (int)ReadULeb(d, ref p);
                long impl = form == FormImplicitConst ? ReadSleb(d, ref p) : 0;
                if (attr == 0 && form == 0)
                {
                    break;
                }

                attrs.Add((attr, form, impl));
            }

            table[code] = new Abbrev(tag, hasChildren, attrs);
        }

        return table;
    }

    private static (long Value, string? Str) ReadForm(byte[] d, ref int p, int form, byte addrSize, long implicitVal,
        (uint Offset, uint Size)? strSec, (uint Offset, uint Size)? lineStrSec)
    {
        switch (form)
        {
            case 0x01: { long v = addrSize == 8 ? (long)BitConverter.ToUInt64(d, p) : BitConverter.ToUInt32(d, p); p += addrSize; return (v, null); }
            case 0x0b: return (d[p++], null);
            case 0x05: { long v = BitConverter.ToUInt16(d, p); p += 2; return (v, null); }
            case 0x06: { long v = BitConverter.ToUInt32(d, p); p += 4; return (v, null); }
            case 0x07: { long v = (long)BitConverter.ToUInt64(d, p); p += 8; return (v, null); }
            case 0x1e: p += 16; return (0, null);
            case 0x0f: return ((long)ReadULeb(d, ref p), null);
            case 0x0d: return (ReadSleb(d, ref p), null);
            case 0x0c: return (d[p++], null);
            case 0x19: return (1, null);
            case FormImplicitConst: return (implicitVal, null);
            case 0x08: { int s = p; while (d[p] != 0) { p++; } p++; return (0, Encoding.ASCII.GetString(d, s, p - 1 - s)); }
            case 0x0e: { uint off = BitConverter.ToUInt32(d, p); p += 4; return (0, ReadStr(d, strSec, off)); }
            case 0x1f: { uint off = BitConverter.ToUInt32(d, p); p += 4; return (0, ReadStr(d, lineStrSec, off)); }
            case 0x1a: ReadULeb(d, ref p); return (0, null);
            case 0x25: p += 1; return (0, null);
            case 0x26: p += 2; return (0, null);
            case 0x27: p += 3; return (0, null);
            case 0x28: p += 4; return (0, null);
            case 0x11: p += 1; return (0, null);
            case 0x12: p += 2; return (0, null);
            case 0x13: p += 4; return (0, null);
            case 0x14: p += 8; return (0, null);
            case 0x15: ReadULeb(d, ref p); return (0, null);
            case 0x10: p += 4; return (0, null);
            case 0x17: p += 4; return (0, null);
            case 0x18: { ulong len = ReadULeb(d, ref p); p += (int)len; return (0, null); }
            case 0x09: { ulong len = ReadULeb(d, ref p); p += (int)len; return (0, null); }
            case 0x0a: { int len = d[p++]; p += len; return (0, null); }
            case 0x03: { int len = BitConverter.ToUInt16(d, p); p += 2 + len; return (0, null); }
            case 0x04: { int len = (int)BitConverter.ToUInt32(d, p); p += 4 + len; return (0, null); }
            case 0x1b: ReadULeb(d, ref p); return (0, null);
            case 0x29: p += 1; return (0, null);
            case 0x2a: p += 2; return (0, null);
            case 0x2b: p += 3; return (0, null);
            case 0x2c: p += 4; return (0, null);
            case 0x22: ReadULeb(d, ref p); return (0, null);
            case 0x23: ReadULeb(d, ref p); return (0, null);
            case FormIndirect: { ulong f = ReadULeb(d, ref p); return ReadForm(d, ref p, (int)f, addrSize, implicitVal, strSec, lineStrSec); }
            default: throw new InvalidDataException($"unhandled DWARF form 0x{form:x}");
        }
    }

    private static string? ReadStr(byte[] d, (uint Offset, uint Size)? sec, uint off)
    {
        if (sec is not { } s || off >= s.Size)
        {
            return null;
        }

        int p = (int)(s.Offset + off);
        int e = p;
        while (e < d.Length && d[e] != 0)
        {
            e++;
        }

        return Encoding.ASCII.GetString(d, p, e - p);
    }

    private static ulong ReadULeb(byte[] d, ref int p)
    {
        ulong result = 0;
        int shift = 0;
        byte b;
        do
        {
            b = d[p++];
            result |= (ulong)(b & 0x7f) << shift;
            shift += 7;
        }
        while ((b & 0x80) != 0);

        return result;
    }

    private static long ReadSleb(byte[] d, ref int p)
    {
        long result = 0;
        int shift = 0;
        byte b;
        do
        {
            b = d[p++];
            result |= (long)(b & 0x7f) << shift;
            shift += 7;
        }
        while ((b & 0x80) != 0);

        if (shift < 64 && (b & 0x40) != 0)
        {
            result |= -(1L << shift);
        }

        return result;
    }
}
